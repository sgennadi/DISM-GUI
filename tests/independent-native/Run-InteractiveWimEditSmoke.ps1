# Real Windows desktop acceptance. This test drives the published application
# through its normal windows and standard file/confirmation dialogs. No hidden
# edit mode or production confirmation override is used.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GuiExe,
    [Parameter(Mandatory)][string]$FixtureWim,
    [Parameter(Mandatory)][string]$LeftTree,
    [Parameter(Mandatory)][string]$RightTree,
    [Parameter(Mandatory)][string]$WorkRoot,
    [Parameter(Mandatory)][string]$EvidencePath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# A Windows PowerShell child of pwsh may inherit PSModulePath entries
# for PowerShell Core. Load only the inbox modules for this exact host.
$env:PSModulePath = [IO.Path]::Combine($PSHOME,'Modules')
foreach ($moduleName in @('Microsoft.PowerShell.Management','Microsoft.PowerShell.Utility')) {
    $manifest = [IO.Path]::Combine($env:PSModulePath,$moduleName,$moduleName + '.psd1')
    if (-not [IO.File]::Exists($manifest)) { throw "Missing Windows PowerShell inbox module: $moduleName" }
    Import-Module -Name $manifest -ErrorAction Stop
}
function Read-Sha256([string]$LiteralPath) {
    # Windows PowerShell does not need the Get-FileHash command/module;
    # use the same read-only locked SHA-256 pattern as the native harness.
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try {
        $file = [IO.File]::Open($LiteralPath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try { return [BitConverter]::ToString($algorithm.ComputeHash($file)).Replace('-','') }
        finally { $file.Dispose() }
    } finally { $algorithm.Dispose() }
}
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'Interactive WIM edit acceptance is limited to disposable hosted Windows runners.'
}
$rootPath = [IO.Path]::GetFullPath($WorkRoot)
$runnerTemp = [IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\') + '\'
if (-not $rootPath.StartsWith($runnerTemp,[StringComparison]::OrdinalIgnoreCase)) { throw 'Test workspace must be below the runner temp directory.' }
$fixture = [IO.Path]::GetFullPath($FixtureWim)
$left = [IO.Path]::GetFullPath($LeftTree)
$right = [IO.Path]::GetFullPath($RightTree)
$gui = [IO.Path]::GetFullPath($GuiExe)
foreach ($path in @($fixture,$left,$right,$gui)) {
    if (-not $path.StartsWith($rootPath.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Test input is outside the generated fixture workspace.' }
}
if ([IO.Path]::GetFileName($fixture) -cne 'fixture.wim' -or [IO.Path]::GetFileName($left) -cne 'left' -or [IO.Path]::GetFileName($right) -cne 'right') { throw 'Expected the generated native-smoke fixture and its source trees.' }
$work = Join-Path $rootPath ('interactive-wim-edit-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$originalHash = (Read-Sha256 $fixture)
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
public static class EditSmokeWin32 {
    [DllImport("user32.dll",SetLastError=true,CharSet=CharSet.Unicode),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern bool PostMessage(IntPtr hwnd,uint msg,IntPtr wp,IntPtr lp);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern bool IsWindowEnabled(IntPtr hwnd);
    delegate bool EnumWindowsProc(IntPtr hwnd,IntPtr lparam);
    [DllImport("user32.dll",SetLastError=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool EnumWindows(EnumWindowsProc callback,IntPtr lparam);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll",CharSet=CharSet.Unicode),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll",CharSet=CharSet.Unicode),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetWindowText(IntPtr hwnd,StringBuilder text,int count);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool EnumChildWindows(IntPtr parent,EnumWindowsProc callback,IntPtr lparam);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32.dll",CharSet=CharSet.Unicode),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetClassName(IntPtr hwnd,StringBuilder text,int count);
    static string ClassName(IntPtr hwnd) {
        StringBuilder value=new StringBuilder(256);
        return GetClassName(hwnd,value,value.Capacity)>0 ? value.ToString() : "";
    }
    static string Caption(IntPtr hwnd) {
        int length=GetWindowTextLength(hwnd);
        if (length<=0) return "";
        StringBuilder value=new StringBuilder(length+1);
        GetWindowText(hwnd,value,value.Capacity);
        return value.ToString();
    }
    // UIA may expose an owned modal form beneath its owner instead of as a
    // desktop child. Enumerate actual visible top-level HWNDs first, restricted
    // to this disposable process and exact caption, then bind to UIA by HWND.
    public static IntPtr[] FindVisibleWindows(uint processId,string title) {
        List<IntPtr> matches=new List<IntPtr>();
        EnumWindowsProc callback=delegate(IntPtr hwnd,IntPtr ignored) {
            uint owner;
            if (GetWindowThreadProcessId(hwnd,out owner)==0 || owner!=processId || !IsWindowVisible(hwnd))
                return true;
            int length=GetWindowTextLength(hwnd);
            if (length<=0) return true;
            StringBuilder caption=new StringBuilder(length+1);
            if (GetWindowText(hwnd,caption,caption.Capacity)>0 &&
                (String.IsNullOrEmpty(title) || String.Equals(caption.ToString(),title,StringComparison.Ordinal)))
                matches.Add(hwnd);
            return true;
        };
        if (!EnumWindows(callback,IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error(),"EnumWindows failed");
        return matches.ToArray();
    }
    // The hosted Windows accessibility providers expose the common-dialog
    // filename and Open controls as Pane, not Edit and Button. Bind the visible,
    // enabled native child in that *exact* owned dialog. Standard Explorer
    // common-dialog IDs from dlgs.h/winuser.h: cmb13=0x47C, edt1=0x480, IDOK=1.
    // See Microsoft Learn, "Open and Save As Dialog Boxes".
    public static IntPtr[] FindFileDialogControls(IntPtr dialog,uint processId,bool filename,string caption,bool saveNameHost) {
        List<IntPtr> matches=new List<IntPtr>();
        uint dialogOwner;
        if (GetWindowThreadProcessId(dialog,out dialogOwner)==0 || dialogOwner!=processId || !IsWindowVisible(dialog))
            return matches.ToArray();
        // OK-only completion is a native message box whose single OK button
        // is ID 2 on the real x86/x64 runners. The confirmation's OK remains
        // ID 1; require exact caption and exact owned dialog in either case.
        int commandId=(String.Equals(caption,"Cancel",StringComparison.OrdinalIgnoreCase) ||
                       (String.Equals(caption,"OK",StringComparison.OrdinalIgnoreCase) &&
                        String.Equals(Caption(dialog),"WIM edit complete",StringComparison.Ordinal))) ? 2 : 1;
        EnumChildWindows(dialog,delegate(IntPtr hwnd,IntPtr ignored) {
            uint owner;
            if (GetWindowThreadProcessId(hwnd,out owner)==0 || owner!=processId || !IsWindowVisible(hwnd) || !IsWindowEnabled(hwnd))
                return true;
            string kind=ClassName(hwnd);
            if (filename && String.Equals(kind,"Edit",StringComparison.OrdinalIgnoreCase)) {
                // The modern Save dialog instead exposes FileNameControlHost
                // and a native Edit (1001) inside a ComboBox. Its ID is also
                // used by an unrelated address toolbar; the class hierarchy
                // and the driver's verified expected prefilled text matter.
                if (saveNameHost && GetDlgCtrlID(hwnd)==1001 &&
                    String.Equals(ClassName(GetAncestor(hwnd,1)),"ComboBox",StringComparison.OrdinalIgnoreCase)) {
                    matches.Add(hwnd);
                    return true;
                }
                // The actual Edit can be nested in multiple combo/host HWNDs
                // with cmb13; walk parents only within the chosen dialog.
                for (IntPtr current=hwnd; current!=IntPtr.Zero && current!=dialog; current=GetAncestor(current,1)) {
                    int id=GetDlgCtrlID(current);
                    if (id==0x47C || id==0x480) { matches.Add(hwnd); break; }
                }
            } else if (!filename && GetDlgCtrlID(hwnd)==commandId && String.Equals(kind,"Button",StringComparison.OrdinalIgnoreCase) &&
                       String.Equals(Caption(hwnd).Replace("&",""),caption,StringComparison.OrdinalIgnoreCase)) {
                matches.Add(hwnd);
            }
            return true;
        },IntPtr.Zero);
        return matches.ToArray();
    }
    public static string[] DescribeDialogChildren(IntPtr dialog,uint processId) {
        List<string> children=new List<string>();
        EnumChildWindows(dialog,delegate(IntPtr hwnd,IntPtr ignored) {
            uint owner;
            if (GetWindowThreadProcessId(hwnd,out owner)==0 || owner!=processId || !IsWindowVisible(hwnd))
                return true;
            if (children.Count<120)
                children.Add("HWND="+hwnd+" | class="+ClassName(hwnd)+" | id="+GetDlgCtrlID(hwnd)+" | enabled="+IsWindowEnabled(hwnd)+" | "+Caption(hwnd));
            return true;
        },IntPtr.Zero);
        return children.ToArray();
    }
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern IntPtr GetAncestor(IntPtr hwnd,uint flags);
    [DllImport("user32.dll",SetLastError=true,CharSet=CharSet.Unicode),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern IntPtr SendMessageTimeout(IntPtr hwnd,uint msg,IntPtr wp,IntPtr lp,uint flags,uint timeout,out IntPtr result);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X; public int Y; }
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern bool ScreenToClient(IntPtr hwnd,ref POINT point);
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left,Top,Right,Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct GUIINFO {
        public uint Size,Flags;
        public IntPtr Active,Focus,Capture,MenuOwner,MoveSize,Caret;
        public RECT CaretRect;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int X,Y; public uint Data,Flags,Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort Vk,Scan; public uint Flags,Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)]
    struct INPUTUNION {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint Type; public INPUTUNION Data; }
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern bool GetClientRect(IntPtr hwnd,out RECT rect);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool ClientToScreen(IntPtr hwnd,ref POINT point);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool GetGUIThreadInfo(uint thread,ref GUIINFO info);
    [DllImport("user32.dll",SetLastError=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint SendInput(uint count,INPUT[] events,int size);
    static bool IsOwnedVisibleEdit(IntPtr dialog,IntPtr edit,uint processId) {
        uint owner,editOwner;
        return GetWindowThreadProcessId(dialog,out owner)!=0 && owner==processId &&
            GetWindowThreadProcessId(edit,out editOwner)!=0 && editOwner==processId &&
            GetAncestor(edit,2)==dialog && IsWindowVisible(dialog) && IsWindowEnabled(dialog) &&
            IsWindowVisible(edit) && IsWindowEnabled(edit) &&
            String.Equals(ClassName(edit),"Edit",StringComparison.OrdinalIgnoreCase);
    }
    static GUIINFO NewGuiInfo() {
        GUIINFO info=new GUIINFO();
        info.Size=(uint)Marshal.SizeOf(typeof(GUIINFO));
        return info;
    }
    public static bool OwnsKeyboardFocus(IntPtr dialog,IntPtr edit,uint processId) {
        if (!IsOwnedVisibleEdit(dialog,edit,processId) || GetForegroundWindow()!=dialog) return false;
        // GetGUIThreadInfo(0) queries the actual foreground input queue; a
        // shell common-dialog child can be hosted on a different GUI thread.
        GUIINFO info=NewGuiInfo();
        return GetGUIThreadInfo(0,ref info) && info.Focus==edit && GetForegroundWindow()==dialog;
    }
    public static string DescribeKeyboardFocus(IntPtr dialog,IntPtr edit,uint processId) {
        uint dialogOwner,editOwner,foregroundOwner;
        uint dialogThread=GetWindowThreadProcessId(dialog,out dialogOwner);
        uint editThread=GetWindowThreadProcessId(edit,out editOwner);
        IntPtr foreground=GetForegroundWindow();
        GetWindowThreadProcessId(foreground,out foregroundOwner);
        GUIINFO info=NewGuiInfo();
        bool got=GetGUIThreadInfo(0,ref info);
        return "dialog="+dialog+" dialogPid="+dialogOwner+" dialogThread="+dialogThread+
               " edit="+edit+" editPid="+editOwner+" editThread="+editThread+
               " expectedPid="+processId+" foreground="+foreground+" foregroundPid="+foregroundOwner+
               " foregroundInfo="+got+" focus="+info.Focus+" active="+info.Active+
               " strictlyOwned="+IsOwnedVisibleEdit(dialog,edit,processId);
    }
    // Use a real desktop click only if the exact owned, enabled Edit is
    // directly under the pointer. No click through another window, and no
    // global keyboard input until the strict foreground/focus check passes.
    public static bool TryFocusOwnedEditWithMouse(IntPtr dialog,IntPtr edit,uint processId) {
        if (!IsOwnedVisibleEdit(dialog,edit,processId)) return false;
        BringWindowToTop(dialog);
        SetForegroundWindow(dialog);
        RECT rect;
        if (!GetClientRect(edit,out rect) || rect.Right<=rect.Left || rect.Bottom<=rect.Top) return false;
        POINT point=new POINT();
        point.X=rect.Left+(rect.Right-rect.Left)/2; point.Y=rect.Top+(rect.Bottom-rect.Top)/2;
        if (!ClientToScreen(edit,ref point) || WindowFromPoint(point)!=edit || !SetCursorPos(point.X,point.Y)) return false;
        POINT actual;
        if (!GetCursorPos(out actual) || actual.X!=point.X || actual.Y!=point.Y ||
            WindowFromPoint(actual)!=edit || !IsOwnedVisibleEdit(dialog,edit,processId)) return false;
        INPUT[] batch=new INPUT[2];
        batch[0].Type=0; batch[0].Data.Mouse.Flags=2;
        batch[1].Type=0; batch[1].Data.Mouse.Flags=4;
        return SendInput((uint)batch.Length,batch,Marshal.SizeOf(typeof(INPUT)))==(uint)batch.Length;
    }
    // Hosted ARM64 may keep another process foreground even after normal
    // activation. In that case send only ordinary Edit input messages to
    // this exact verified child HWND, never global keyboard input. Unlike
    // WM_SETTEXT, WM_CHAR uses the normal text-editing path and notifications.
    public static void TypeIntoOwnedEditByMessages(IntPtr dialog,IntPtr edit,uint processId,string text) {
        if (!IsOwnedVisibleEdit(dialog,edit,processId)) throw new InvalidOperationException("Refusing non-owned Save filename edit messages.");
        IntPtr result;
        if (SendMessageTimeout(edit,0xB1,IntPtr.Zero,new IntPtr(-1),2,2000,out result)==IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not select existing Save filename.");
        foreach (char c in text) {
            if (!IsOwnedVisibleEdit(dialog,edit,processId)) throw new InvalidOperationException("Owned Save filename edit changed during input.");
            if (!PostMessage(edit,0x102,new IntPtr((int)c),new IntPtr(1)))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not post Save filename character.");
        }
    }
    static INPUT Key(ushort vk,ushort scan,uint flags) {
        INPUT input=new INPUT();
        input.Type=1;
        input.Data.Keyboard.Vk=vk;
        input.Data.Keyboard.Scan=scan;
        input.Data.Keyboard.Flags=flags;
        return input;
    }
    // Modern Save dialogs can accept WM_SETTEXT into the visible native
    // Edit but keep their previous internal filename. Drive the owned
    // field through actual keyboard input instead. Never inject into an
    // unverified foreground/focus: this runs only on disposable CI desktops.
    public static void TypeIntoFocusedEdit(IntPtr dialog,IntPtr edit,uint processId,string text) {
        if (!OwnsKeyboardFocus(dialog,edit,processId)) throw new InvalidOperationException("Refusing keyboard input without exact owned Save dialog focus.");
        List<INPUT> events=new List<INPUT>();
        events.Add(Key(0x11,0,0)); events.Add(Key(0x41,0,0));
        events.Add(Key(0x41,0,2)); events.Add(Key(0x11,0,2));
        foreach (char c in text) {
            events.Add(Key(0,c,4)); events.Add(Key(0,c,6));
        }
        INPUT[] batch=events.ToArray();
        if (!OwnsKeyboardFocus(dialog,edit,processId)) throw new InvalidOperationException("Save filename focus changed before input.");
        uint sent=SendInput((uint)batch.Length,batch,Marshal.SizeOf(typeof(INPUT)));
        if (sent!=(uint)batch.Length) throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not send the complete Save filename keyboard input.");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct LUID { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)]
    struct PRIVILEGE { public uint Count; public LUID Luid; public uint Attributes; }
    [DllImport("kernel32.dll"),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll",SetLastError=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll",SetLastError=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool OpenProcessToken(IntPtr h,uint access,out IntPtr token);
    [DllImport("advapi32.dll",SetLastError=true,CharSet=CharSet.Unicode),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool LookupPrivilegeValue(string system,string name,out LUID luid);
    [DllImport("advapi32.dll",SetLastError=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern bool AdjustTokenPrivileges(IntPtr token,bool disable,ref PRIVILEGE state,uint size,out PRIVILEGE previous,out uint returned);
    [DllImport("wimgapi.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr WIMCreateFile(string path,uint access,uint disposition,uint flags,uint compression,IntPtr result);
    [DllImport("wimgapi.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool WIMSetTemporaryPath(IntPtr wim,string path);
    [DllImport("wimgapi.dll",SetLastError=true,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint WIMGetImageCount(IntPtr wim);
    [DllImport("wimgapi.dll",SetLastError=true,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr WIMLoadImage(IntPtr wim,uint index);
    [DllImport("wimgapi.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool WIMApplyImage(IntPtr image,string destination,uint flags);
    [DllImport("wimgapi.dll",SetLastError=true,ExactSpelling=true),DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool WIMCloseHandle(IntPtr h);
    static Exception Error(string operation) { return new Win32Exception(Marshal.GetLastWin32Error(), operation + " failed (" + Marshal.GetLastWin32Error() + ")"); }
    static bool Invalid(IntPtr h) { return h == IntPtr.Zero || h == new IntPtr(-1); }
    static void CloseWim(IntPtr h) {
        if (!Invalid(h) && !WIMCloseHandle(h)) throw Error("WIMCloseHandle");
    }
    // Read-only Microsoft WIMGAPI cross-reader. Reuse the ISO-WCX native
    // apply flags (VERIFY | NO_RP_FIX). No mount, no image write or capture.
    // Privileges are temporary in this isolated test process, never the GUI.
    public static void ApplyVerified(string path, uint index, string temp, string destination) {
        if (!Directory.Exists(destination) || Directory.GetFileSystemEntries(destination).Length != 0)
            throw new IOException("Readback destination must be a fresh empty directory.");
        IntPtr token;
        if (!OpenProcessToken(GetCurrentProcess(),0x28,out token)) throw Error("OpenProcessToken");
        PRIVILEGE[] previous = new PRIVILEGE[3];
        int changed = 0;
        try {
            foreach (string name in new string[] {"SeBackupPrivilege","SeRestorePrivilege","SeSecurityPrivilege"}) {
                PRIVILEGE enable = new PRIVILEGE(); enable.Count=1; enable.Attributes=2;
                if (!LookupPrivilegeValue(null,name,out enable.Luid)) throw Error("LookupPrivilegeValue: " + name);
                uint returned;
                bool adjusted=AdjustTokenPrivileges(token,false,ref enable,(uint)Marshal.SizeOf(typeof(PRIVILEGE)),out previous[changed],out returned);
                int last=Marshal.GetLastWin32Error();
                if (!adjusted || last != 0) throw new Win32Exception(last,"Cannot enable test-only " + name);
                changed++;
            }
            using (FileStream guard=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read)) {
                IntPtr wim=WIMCreateFile(path,0x80000000u,3,2,0,IntPtr.Zero);
                if (Invalid(wim)) throw Error("WIMCreateFile (read-only)");
                try {
                    if (!WIMSetTemporaryPath(wim,temp)) throw Error("WIMSetTemporaryPath");
                    if (WIMGetImageCount(wim) != 2) throw new IOException("WIMGAPI did not read both image indexes.");
                    IntPtr image=WIMLoadImage(wim,index);
                    if (Invalid(image)) throw Error("WIMLoadImage");
                    try { if (!WIMApplyImage(image,destination,0x102)) throw Error("WIMApplyImage (verify)"); }
                    finally { CloseWim(image); }
                } finally { CloseWim(wim); }
            }
        } finally {
            try {
                for (int i=changed-1;i>=0;i--) {
                    if (previous[i].Count==0) continue;
                    PRIVILEGE ignored; uint returned;
                    bool restored=AdjustTokenPrivileges(token,false,ref previous[i],(uint)Marshal.SizeOf(typeof(PRIVILEGE)),out ignored,out returned);
                    if (!restored || Marshal.GetLastWin32Error()!=0) throw Error("Restore test privileges");
                }
            } finally { CloseHandle(token); }
        }
    }
}
'@
$null = [EditSmokeWin32]::SetThreadDpiAwarenessContext([IntPtr](-4))
$all = [Windows.Automation.Condition]::TrueCondition
$desc = [Windows.Automation.TreeScope]::Descendants
$nameProperty = [Windows.Automation.AutomationElement]::NameProperty
$typeProperty = [Windows.Automation.AutomationElement]::ControlTypeProperty
$proc = $null
$state = [ordered]@{commit=$env:GITHUB_SHA;architecture=$env:TARGET_ARCH;guiSha256=(Read-Sha256 $gui);fixtureSha256=$originalHash;dpi=0;completed=@();readback=@();error=$null;result='FAIL'}
function Find-Window([string]$Title) {
    if ($null -eq $proc -or $proc.HasExited) { throw 'Published GUI exited unexpectedly.' }
    # On all three Windows runner architectures the actual WIM 360 modal
    # is a descendant of MainWindow in UIA, not a direct desktop child.
    # Native EnumWindows includes owned top-level forms and file dialogs.
    $windows = @([EditSmokeWin32]::FindVisibleWindows([uint32]$proc.Id,$Title))
    if ($windows.Count -gt 1) { throw "Ambiguous visible GUI windows with caption '$Title': $($windows.Count)" }
    if ($windows.Count -eq 1) {
        Assert-Owned $windows[0]
        $window = [Windows.Automation.AutomationElement]::FromHandle($windows[0])
        if ($null -eq $window -or $window.Current.ProcessId -ne $proc.Id) { throw "Cannot bind the owned GUI window '$Title' to UI Automation." }
        return $window
    }
}
function Wait-Value([scriptblock]$Probe,[string]$What,[int]$Seconds=30) {
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    $last = ''
    do {
        try {
            $value = & $Probe
            if ($null -ne $value -and ($value -isnot [bool] -or $value)) { return $value }
        } catch { $last = $_.Exception.Message }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $until)
    throw "Timed out: $What. Last observation: $last"
}
function Window([string]$Title) { Wait-Value { Find-Window $Title } "window '$Title'" }
function Find-Named([Windows.Automation.AutomationElement]$Parent,[string]$Name,[Windows.Automation.ControlType]$Type,[bool]$Enabled=$true) {
    $condition = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]@(
        [Windows.Automation.PropertyCondition]::new($nameProperty,$Name),
        [Windows.Automation.PropertyCondition]::new($typeProperty,$Type)))
    $found = @($Parent.FindAll($desc,$condition) | Where-Object { -not $_.Current.IsOffscreen -and (-not $Enabled -or $_.Current.IsEnabled) })
    if ($found.Count -eq 1) { return $found[0] }
}
function Named([Windows.Automation.AutomationElement]$Parent,[string]$Name,[Windows.Automation.ControlType]$Type,[bool]$Enabled=$true) {
    Wait-Value { Find-Named $Parent $Name $Type $Enabled } "control '$Name'"
}
function Assert-Owned([IntPtr]$Hwnd) {
    [uint32]$owner = 0
    if ($Hwnd -eq [IntPtr]::Zero -or [EditSmokeWin32]::GetWindowThreadProcessId($Hwnd,[ref]$owner) -eq 0 -or $owner -ne $proc.Id) { throw 'Refusing an interaction outside the published test process.' }
}
function Post-Owned([IntPtr]$Hwnd,[uint32]$Message,[IntPtr]$WParam,[IntPtr]$LParam) {
    Assert-Owned $Hwnd
    if (-not [EditSmokeWin32]::PostMessage($Hwnd,$Message,$WParam,$LParam)) { throw 'Cannot post UI action to test window.' }
}
function Click([Windows.Automation.AutomationElement]$Button) {
    if ($Button.Current.ProcessId -ne $proc.Id -or -not $Button.Current.IsEnabled) { throw 'Refusing disabled or foreign UI control.' }
    $handle = [IntPtr]$Button.Current.NativeWindowHandle
    if ($handle -ne [IntPtr]::Zero) {
        # A posted button click doesn't block the driver while a modal dialog
        # opened by the real button handler is waiting for input.
        $top = [EditSmokeWin32]::GetAncestor($handle,2)
        Assert-Owned $top
        $null = [EditSmokeWin32]::SetForegroundWindow($top)
        Post-Owned $handle 0xF5 ([IntPtr]::Zero) ([IntPtr]::Zero)
    } else {
        $pattern = $null
        if (-not $Button.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) { throw 'Button has no Invoke pattern or native handle.' }
        $pattern.Invoke()
    }
}
function Button($Parent,[string]$Name,[bool]$Enabled=$true) { Named $Parent $Name ([Windows.Automation.ControlType]::Button) $Enabled }
function Set-EditValue($Edit,[string]$Text) {
    if ($Edit.Current.ProcessId -ne $proc.Id -or -not $Edit.Current.IsEnabled) { throw 'Refusing foreign/disabled edit field.' }
    $pattern = $null
    if ($Edit.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$pattern) -and -not $pattern.Current.IsReadOnly) {
        try {
            $pattern.SetValue($Text)
            if ($pattern.Current.Value -ceq $Text) { return }
        } catch { Write-Host ('UIA ValuePattern unavailable; trying owned native edit: ' + $_.Exception.Message) }
    }
    # Some classic textbox providers omit ValuePattern.
    Set-NativeEditValue ([IntPtr]$Edit.Current.NativeWindowHandle) $Text
}
function Set-NativeEditValue([IntPtr]$handle,[string]$Text) {
    # Verify the resulting text, not SendKeys to whichever application
    # happens to have focus.
    Assert-Owned $handle
    if (-not [EditSmokeWin32]::IsWindowEnabled($handle)) { throw 'Refusing disabled native edit field.' }
    $buffer = [Runtime.InteropServices.Marshal]::StringToHGlobalUni($Text)
    $read = [Runtime.InteropServices.Marshal]::AllocHGlobal(($Text.Length + 2) * 2)
    try {
        $result = [IntPtr]::Zero
        if ([EditSmokeWin32]::SendMessageTimeout($handle,0xC,[IntPtr]::Zero,$buffer,2,2000,[ref]$result) -eq [IntPtr]::Zero -or $result -eq [IntPtr]::Zero) { throw 'Native edit field rejected the test path.' }
        if ([EditSmokeWin32]::SendMessageTimeout($handle,0xD,[IntPtr]($Text.Length + 2),$read,2,2000,[ref]$result) -eq [IntPtr]::Zero -or [Runtime.InteropServices.Marshal]::PtrToStringUni($read) -cne $Text) { throw 'Native edit field did not retain the test path.' }
    } finally {
        [Runtime.InteropServices.Marshal]::FreeHGlobal($read)
        [Runtime.InteropServices.Marshal]::FreeHGlobal($buffer)
    }
}
function File-NameEdit($Dialog) {
    $condition = [Windows.Automation.PropertyCondition]::new($typeProperty,[Windows.Automation.ControlType]::Edit)
    $edits = @($Dialog.FindAll($desc,$condition) | Where-Object { $_.Current.IsEnabled -and -not $_.Current.IsOffscreen })
    $matches = @($edits | Where-Object { $_.Current.Name -match '^File name:?$' -or $_.Current.AutomationId -eq '1148' })
    if ($matches.Count -eq 1) { return $matches[0] }
    $combo = $Dialog.FindFirst($desc,[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,'1148'))
    if ($null -ne $combo) {
        $matches = @($combo.FindAll($desc,$condition) | Where-Object { $_.Current.IsEnabled -and -not $_.Current.IsOffscreen })
        if ($matches.Count -eq 1) { return $matches[0] }
    }
}
function Read-NativeEditValue([IntPtr]$Handle) {
    Assert-Owned $Handle
    if (-not [EditSmokeWin32]::IsWindowEnabled($Handle)) { throw 'Refusing disabled native edit field.' }
    $capacity = 4096
    $buffer = [Runtime.InteropServices.Marshal]::AllocHGlobal($capacity * 2)
    try {
        $result = [IntPtr]::Zero
        if ([EditSmokeWin32]::SendMessageTimeout($Handle,0xD,[IntPtr]$capacity,$buffer,2,2000,[ref]$result) -eq [IntPtr]::Zero -or $result.ToInt64() -ge ($capacity-1)) { throw 'Could not read untruncated native edit text.' }
        return [Runtime.InteropServices.Marshal]::PtrToStringUni($buffer)
    } finally { [Runtime.InteropServices.Marshal]::FreeHGlobal($buffer) }
}
function Find-DialogNativeControl([IntPtr]$Dialog,[bool]$FileName,[string]$Command,[string]$ExpectedSaveName='') {
    Assert-Owned $Dialog
    $controls = @([EditSmokeWin32]::FindFileDialogControls($Dialog,[uint32]$proc.Id,$FileName,$Command,($FileName -and -not [string]::IsNullOrEmpty($ExpectedSaveName))))
    if ($FileName -and $ExpectedSaveName) {
        # The new Save dialog was observed on every architecture with native
        # Edit/1001 and the actual fixture-edited prefill. Require the prefill
        # from the real source before writing; the address/search field can
        # never accidentally receive the output path.
        $controls = @($controls | Where-Object {
            $value = Read-NativeEditValue $_
            $value -ceq $ExpectedSaveName -or $value -ceq ($ExpectedSaveName + '.wim')
        })
    }
    if ($controls.Count -gt 1) { throw "Ambiguous native dialog controls (filename=$FileName, command=$Command): $($controls.Count)" }
    if ($controls.Count -eq 1) {
        Assert-Owned $controls[0]
        if ([EditSmokeWin32]::GetAncestor($controls[0],2) -ne $Dialog) { throw 'Native control is outside the exact file dialog.' }
        return $controls[0]
    }
}
function Type-SaveName([IntPtr]$Dialog,[IntPtr]$Edit,[string]$Path) {
    Assert-Owned $Dialog
    Assert-Owned $Edit
    if ([EditSmokeWin32]::GetAncestor($Edit,2) -ne $Dialog) { throw 'Save edit is outside the exact file dialog.' }
    $null = [EditSmokeWin32]::SetForegroundWindow($Dialog)
    if (-not [EditSmokeWin32]::OwnsKeyboardFocus($Dialog,$Edit,[uint32]$proc.Id)) {
        Write-Host ('Save focus before activation: ' + [EditSmokeWin32]::DescribeKeyboardFocus($Dialog,$Edit,[uint32]$proc.Id))
        try { $editAutomation = [Windows.Automation.AutomationElement]::FromHandle($Edit); $editAutomation.SetFocus() } catch { Write-Host ('UIA native edit focus unavailable: ' + $_.Exception.Message) }
        if (-not [EditSmokeWin32]::OwnsKeyboardFocus($Dialog,$Edit,[uint32]$proc.Id)) {
            $clicked = [EditSmokeWin32]::TryFocusOwnedEditWithMouse($Dialog,$Edit,[uint32]$proc.Id)
            Write-Host "Exact owned Save Edit pointer click sent: $clicked"
        }
    }
    $keyboardFocus = $false
    try {
        $null = Wait-Value { [EditSmokeWin32]::OwnsKeyboardFocus($Dialog,$Edit,[uint32]$proc.Id) } 'exact Save filename keyboard focus' 5
        $keyboardFocus = $true
    } catch {
        Write-Host ('Global input not allowed: ' + [EditSmokeWin32]::DescribeKeyboardFocus($Dialog,$Edit,[uint32]$proc.Id))
    }
    if ($keyboardFocus) {
        [EditSmokeWin32]::TypeIntoFocusedEdit($Dialog,$Edit,[uint32]$proc.Id,$Path)
    } else {
        [EditSmokeWin32]::TypeIntoOwnedEditByMessages($Dialog,$Edit,[uint32]$proc.Id,$Path)
    }
    $null = Wait-Value { (Read-NativeEditValue $Edit) -ceq $Path } 'actual typed Save filename' 10
    if ($keyboardFocus) {
        Write-Host 'Save filename typed with exact owned keyboard focus and verified native text.'
    } else {
        Write-Host 'Save filename typed by exact owned native Edit character messages and verified native text; no global input.'
    }
}
function Click-DialogCommand($Dialog,[string]$Command) {
    if ($Command -notin @('Open','Save','OK','Cancel')) { throw 'Unexpected dialog command.' }
    $hwnd=[IntPtr]$Dialog.Current.NativeWindowHandle
    Assert-Owned $hwnd
    $buttonControl = Wait-Value {
        $uia = Find-Named $Dialog $Command ([Windows.Automation.ControlType]::Button)
        if ($null -ne $uia) { return $uia }
        Find-DialogNativeControl $hwnd $false $Command
    } "command '$Command' in $($Dialog.Current.Name)"
    if ($buttonControl -is [IntPtr]) {
        Assert-Owned $buttonControl
        if (-not [EditSmokeWin32]::IsWindowEnabled($buttonControl) -or [EditSmokeWin32]::GetAncestor($buttonControl,2) -ne $hwnd) { throw 'Refusing disabled or foreign native dialog button.' }
        $null = [EditSmokeWin32]::SetForegroundWindow($hwnd)
        Post-Owned $buttonControl 0xF5 ([IntPtr]::Zero) ([IntPtr]::Zero)
        Write-Host "Clicked native dialog button: $Command"
    } else {
        Click $buttonControl
    }
}
function Choose-File([string]$Title,[string]$Path,[string]$Command,[string]$ExpectedSaveName='') {
    $dialog = Window $Title
    $hwnd = [IntPtr]$dialog.Current.NativeWindowHandle
    Assert-Owned $hwnd
    $field = Wait-Value {
        $uia = File-NameEdit $dialog
        if ($null -ne $uia) { return $uia }
        Find-DialogNativeControl $hwnd $true '' $ExpectedSaveName
    } "file-name field in $Title"
    if ($Command -eq 'Save') {
        $target = if ($field -is [IntPtr]) { $field } else { [IntPtr]$field.Current.NativeWindowHandle }
        Type-SaveName $hwnd $target $Path
    } elseif ($field -is [IntPtr]) {
        Set-NativeEditValue $field $Path
        Write-Host "Native common-dialog filename control verified: $Title"
    } else {
        Set-EditValue $field $Path
    }
    Click-DialogCommand $dialog $Command
}
function Close-Window([string]$Title) {
    $window = Window $Title
    $handle = [IntPtr]$window.Current.NativeWindowHandle
    Post-Owned $handle 0x10 ([IntPtr]::Zero) ([IntPtr]::Zero)
    $null = Wait-Value { $null -eq (Find-Window $Title) } "closing $Title"
}
$mainTitle = 'DISM GUI Independent - .NET 11'
$compareTitle = 'WIM 360 - Metadata comparison'
$browserTitle = 'WIM 360 - Files - Index 1'
function Open-Browser([string]$Source) {
    $main = Window $mainTitle
    Set-EditValue (Named $main 'Image path' ([Windows.Automation.ControlType]::Edit)) $Source
    Click (Button $main 'WIM 360')
    $compare = Window $compareTitle
    Click (Button $compare 'Browse left')
    $browser = Window $browserTitle
    $null = Button $browser 'Add file...'
    $handle = [IntPtr]$browser.Current.NativeWindowHandle
    Assert-Owned $handle
    $dpi = [EditSmokeWin32]::GetDpiForWindow($handle)
    if ($dpi -ne 192) { throw "Interactive WIM edit must use measured 192 DPI; actual=$dpi" }
    $state.dpi = $dpi
    return $browser
}
function Select-EditedFile($Browser) {
    Set-EditValue (Named $Browser 'Filter this folder' ([Windows.Automation.ControlType]::Edit)) 'ui-edit.bin'
    $grid = Wait-Value {
        $found = @($Browser.FindAll($desc,[Windows.Automation.PropertyCondition]::new($nameProperty,'WIM directory entries')) | Where-Object { -not $_.Current.IsOffscreen })
        if ($found.Count -eq 1) { $found[0] }
    } 'directory grid'
    $gridPattern = $null
    if (-not $grid.TryGetCurrentPattern([Windows.Automation.GridPattern]::Pattern,[ref]$gridPattern)) { throw 'Directory grid accessibility pattern unavailable.' }
    $null = Wait-Value { $gridPattern.Current.RowCount -eq 1 } 'one filtered file row'
    $cell = $gridPattern.GetItem(0,0)
    $selection = $null
    if ($cell.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$selection)) {
        try { $selection.Select() } catch { Write-Host ('UIA cell selection unavailable; trying scoped grid click: ' + $_.Exception.Message) }
    }
    if ($null -eq (Find-Named $Browser 'Replace selected...' ([Windows.Automation.ControlType]::Button))) {
        # A DataGridView cell may not expose SelectionItem. Post an actual
        # mouse click to its grid; UIA supplies the measured physical bounds.
        try { $grid.SetFocus() } catch {}
        $bounds = $cell.Current.BoundingRectangle
        if ($bounds.IsEmpty -or $cell.Current.IsOffscreen) { throw 'Filtered file cell is not visibly selectable.' }
        $hwnd = [IntPtr]$grid.Current.NativeWindowHandle
        Assert-Owned $hwnd
        $point = New-Object EditSmokeWin32+POINT
        $point.X = [int]($bounds.Left + [Math]::Min(20,$bounds.Width/2))
        $point.Y = [int]($bounds.Top + $bounds.Height/2)
        if (-not [EditSmokeWin32]::ScreenToClient($hwnd,[ref]$point) -or $point.X -lt 0 -or $point.Y -lt 0 -or $point.X -gt 32767 -or $point.Y -gt 32767) { throw 'Invalid grid cell coordinates.' }
        $xy = [IntPtr]($point.X -bor ($point.Y -shl 16))
        Post-Owned $hwnd 0x201 ([IntPtr]1) $xy
        Post-Owned $hwnd 0x202 ([IntPtr]::Zero) $xy
    }
    $null = Button $Browser 'Replace selected...'
    $null = Button $Browser 'Delete selected...'
}
function Start-Edit($Browser,[string]$Mode,[string]$PayloadPath,[string]$Output,[string]$Source,[string]$ImagePath) {
    $buttonName = switch ($Mode) { 'add' {'Add file...'} 'replace' {'Replace selected...'} 'delete' {'Delete selected...'} default {throw 'Invalid edit mode.'} }
    Click (Button $Browser $buttonName)
    if ($Mode -ne 'delete') {
        $title = if ($Mode -eq 'add') {'Select file to add'} else {'Select replacement file'}
        Choose-File $title $PayloadPath 'Open'
    }
    Choose-File 'Save edited copy as a new WIM' $Output 'Save' ([IO.Path]::GetFileNameWithoutExtension($Source) + '-edited')
    $confirm = Window "Confirm WIM file $Mode"
    $message = @($confirm.FindAll($desc,$all) | ForEach-Object { $_.Current.Name }) -join [Environment]::NewLine
    foreach ($expected in @($Source,$Output,$ImagePath,'index 1')) {
        if (-not $message.Contains($expected)) { throw "Confirmation does not show reviewed value: $expected" }
    }
    if ($Mode -ne 'delete' -and -not $message.Contains($PayloadPath)) { throw 'Confirmation does not show the input file.' }
    if (Test-Path -LiteralPath $Output) { throw 'Output exists before confirmation.' }
    $handle = [IntPtr]$confirm.Current.NativeWindowHandle
    Assert-Owned $handle
    $default = [IntPtr]::Zero
    if ([EditSmokeWin32]::SendMessageTimeout($handle,0x400,[IntPtr]::Zero,[IntPtr]::Zero,2,2000,[ref]$default) -eq [IntPtr]::Zero -or ($default.ToInt64() -band 0xFFFF) -ne 2) {
        throw 'Confirmation does not default to Cancel.'
    }
    return $confirm
}
function Complete-Edit($Confirmation,[string]$Output) {
    Click-DialogCommand $Confirmation 'OK'
    $finished = Window 'WIM edit complete'
    if (-not (Test-Path -LiteralPath $Output -PathType Leaf)) { throw 'GUI reported completion without a new WIM.' }
    $message = @($finished.FindAll($desc,$all) | ForEach-Object { $_.Current.Name }) -join [Environment]::NewLine
    if (-not $message.Contains($Output)) { throw 'GUI completion did not name the new WIM.' }
    Click-DialogCommand $finished 'OK'
    $null = Wait-Value { $null -eq (Find-Window 'WIM edit complete') } 'completion dialog closed'
}
function Tree-Map([string]$Directory) {
    $base = [IO.Path]::GetFullPath($Directory).TrimEnd('\') + '\'
    $map = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($base))
    while ($pending.Count) {
        $dir = $pending.Pop()
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse directory in generated/readback fixture.' }
        foreach ($item in $dir.GetFileSystemInfos()) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse file in generated/readback fixture.' }
            $relative = $item.FullName.Substring($base.Length)
            if ($item -is [IO.DirectoryInfo]) {
                $map.Add($relative,'DIRECTORY')
                $pending.Push($item)
            } else {
                $map.Add($relative,(Read-Sha256 $item.FullName))
            }
        }
    }
    return ,$map
}
function Assert-Tree($Expected,$Actual,[string]$Caption) {
    if ($Expected.Count -ne $Actual.Count) { throw "$Caption : tree count mismatch ($($Expected.Count) versus $($Actual.Count))." }
    foreach ($key in $Expected.Keys) {
        if (-not $Actual.ContainsKey($key) -or $Actual[$key] -cne $Expected[$key]) { throw "$Caption : path or SHA-256 mismatch at $key" }
    }
}
function Verify-Readback([string]$Image,[string]$Phase,[string]$ExpectedEditHash) {
    $before = (Read-Sha256 $Image)
    $temp = Join-Path $work "$Phase-temp"
    $one = Join-Path $work "$Phase-index1"
    $two = Join-Path $work "$Phase-index2"
    $null = New-Item -ItemType Directory -Path $temp,$one,$two
    [EditSmokeWin32]::ApplyVerified($Image,1,$temp,$one)
    [EditSmokeWin32]::ApplyVerified($Image,2,$temp,$two)
    $expected1 = Tree-Map $left
    if ($ExpectedEditHash) { $expected1.Add('ui-edit.bin',$ExpectedEditHash) }
    $expected2 = Tree-Map $right
    $actual1 = Tree-Map $one
    $actual2 = Tree-Map $two
    Assert-Tree $expected1 $actual1 "$Phase index 1"
    Assert-Tree $expected2 $actual2 "$Phase index 2"
    if ((Read-Sha256 $Image) -cne $before) { throw 'Read-only WIMGAPI changed the edited WIM.' }
    $state.readback += [ordered]@{phase=$Phase;sha256=$before;index1Entries=$actual1.Count;index2Entries=$actual2.Count}
    Write-Host "PASS: Microsoft WIMGAPI verified both complete trees and exact SHA-256 bytes for $Phase."
}
try {
    $payload = Join-Path $work 'ui-edit.bin'
    $replacement = Join-Path $work 'replacement.bin'
    $cancelled = Join-Path $work 'cancelled.wim'
    $added = Join-Path $work 'added.wim'
    $replaced = Join-Path $work 'replaced.wim'
    $deleted = Join-Path $work 'deleted.wim'
    [IO.File]::WriteAllBytes($payload,[byte[]](0,10,13,26,128,255))
    [IO.File]::WriteAllBytes($replacement,[byte[]](255,9,0,27,13,10,1))
    $proc = Start-Process -FilePath $gui -WorkingDirectory (Split-Path -Parent $gui) -PassThru
    $browser = Open-Browser $fixture
    $confirmation = Start-Edit $browser add $payload $cancelled $fixture '\ui-edit.bin'
    Click-DialogCommand $confirmation 'Cancel'
    $null = Button $browser 'Add file...'
    if (Test-Path -LiteralPath $cancelled) { throw 'Confirmation Cancel created an output.' }
    $state.completed += 'confirmation-cancel'
    Write-Host 'PASS: normal confirmation defaults to Cancel, rejection publishes nothing.'

    $confirmation = Start-Edit $browser add $payload $added $fixture '\ui-edit.bin'
    Complete-Edit $confirmation $added
    $state.completed += 'add'
    Close-Window $browserTitle
    Close-Window $compareTitle
    Verify-Readback $added 'add' (Read-Sha256 $payload)

    $browser = Open-Browser $added
    Select-EditedFile $browser
    $confirmation = Start-Edit $browser replace $replacement $replaced $added '\ui-edit.bin'
    Complete-Edit $confirmation $replaced
    $state.completed += 'replace'
    Close-Window $browserTitle
    Close-Window $compareTitle
    Verify-Readback $replaced 'replace' (Read-Sha256 $replacement)

    $browser = Open-Browser $replaced
    Select-EditedFile $browser
    $confirmation = Start-Edit $browser delete '' $deleted $replaced '\ui-edit.bin'
    Complete-Edit $confirmation $deleted
    $state.completed += 'delete'
    Close-Window $browserTitle
    Close-Window $compareTitle
    Verify-Readback $deleted 'delete' ''

    # A sizeable local payload makes the enabled Cancel edit button genuinely
    # observable during native processing. The driver never changes the
    # backend or injects a fake cancellation hook.
    $large = Join-Path $work 'cancel-payload.bin'
    $stream = [IO.File]::Open($large,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.SetLength(1073741824L) } finally { $stream.Dispose() }
    $browser = Open-Browser $fixture
    $cancelControl = Button $browser 'Cancel edit' $false
    $cancelHwnd = [IntPtr]$cancelControl.Current.NativeWindowHandle
    Assert-Owned $cancelHwnd
    $confirmation = Start-Edit $browser add $large $cancelled $fixture '\cancel-payload.bin'
    Click-DialogCommand $confirmation 'OK'
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (-not [EditSmokeWin32]::IsWindowEnabled($cancelHwnd) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 20 }
    if (-not [EditSmokeWin32]::IsWindowEnabled($cancelHwnd)) { throw 'Cancel edit was not observed during actual operation.' }
    Post-Owned $cancelHwnd 0xF5 ([IntPtr]::Zero) ([IntPtr]::Zero)
    $null = Wait-Value {
        $null -ne (Find-Named $browser 'Edit cancelled before publication. No new WIM published.' ([Windows.Automation.ControlType]::Text))
    } 'native edit cancelled and cleanup complete' 90
    if (Test-Path -LiteralPath $cancelled) { throw 'Cancelled GUI operation published a WIM.' }
    if (@(Get-ChildItem -LiteralPath $work -Force -Directory -Filter '.dism-gui-edit-*').Count -ne 0) { throw 'Cancelled GUI operation left native edit staging.' }
    $state.completed += 'active-cancel'
    Write-Host 'PASS: actual enabled Cancel edit button cancelled native operation and cleanup completed.'
    Close-Window $browserTitle
    Close-Window $compareTitle
    $main = Window $mainTitle
    $mainHwnd = [IntPtr]$main.Current.NativeWindowHandle
    Post-Owned $mainHwnd 0x10 ([IntPtr]::Zero) ([IntPtr]::Zero)
    if (-not $proc.WaitForExit(15000)) { throw 'Published GUI did not close.' }
    if ((Read-Sha256 $fixture) -cne $originalHash) { throw 'GUI changed the original WIM.' }
    foreach ($phase in $state.readback) {
        $path = switch ($phase.phase) { 'add' {$added} 'replace' {$replaced} 'delete' {$deleted} }
        if ((Read-Sha256 $path) -cne $phase.sha256) { throw 'A subsequent GUI operation changed an earlier WIM.' }
    }
    $state.result = 'PASS'
    Write-Host 'PASS: real WIM 360 dialogs, add/replace/delete and cancellation at measured 192 DPI; all original WIM bytes preserved.'
} catch {
    $state.error = $_.Exception.ToString()
    # Capture only windows from the disposable published GUI; useful when
    # Windows changes its accessibility provider or a native dialog fails.
    if ($null -ne $proc -and -not $proc.HasExited) {
        try {
            foreach ($hwnd in [EditSmokeWin32]::FindVisibleWindows([uint32]$proc.Id,$null)) {
                Assert-Owned $hwnd
                $top = [Windows.Automation.AutomationElement]::FromHandle($hwnd)
                Write-Host ('Edit smoke window: ' + $top.Current.Name + ' | HWND=' + $hwnd)
                if ($top.Current.Name -in @('Select file to add','Select replacement file','Save edited copy as a new WIM','WIM edit complete') -or $top.Current.Name -like 'Confirm WIM file *') {
                    foreach ($native in [EditSmokeWin32]::DescribeDialogChildren($hwnd,[uint32]$proc.Id)) {
                        Write-Host ('  Native child: ' + $native)
                    }
                }
                foreach ($control in @($top.FindAll($desc,$all) | Select-Object -First 60)) {
                    try { Write-Host ('  ' + $control.Current.ControlType.ProgrammaticName + ' | ' + $control.Current.Name + ' | id=' + $control.Current.AutomationId) } catch {}
                }
            }
        } catch {}
    }
    throw
} finally {
    if ($null -ne $proc) {
        if (-not $proc.HasExited) { $proc.Kill(); $proc.WaitForExit() }
        $proc.Dispose()
    }
    if ((Read-Sha256 $fixture) -cne $originalHash) { $state.result='FAIL'; $state.error='Original WIM digest changed.' }
    $state | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $EvidencePath -Encoding UTF8
    if ($state.result -eq 'PASS') {
        # Only this successful test's unique fixture workspace, never input WIMs.
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
