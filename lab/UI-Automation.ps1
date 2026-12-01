param(
    [Parameter(Mandatory)][ValidateSet('inspect','invoke','select','text','close','capture','tray','assert','expand','click','key')][string]$Action,
    [string]$Value,
    [string]$Name,
    [string]$ProcessName = 'LanBridge.Desktop',
    [int]$ProcessId,
    [int]$TimeoutSeconds=12
)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class DesktopAwareness {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out Rect rect, int size);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, int flags);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, UIntPtr wp, IntPtr lp);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
}
"@
[DesktopAwareness]::SetProcessDPIAware() | Out-Null
$tree = [Windows.Automation.TreeScope]::Descendants
$byName = [Windows.Automation.AutomationElement]::NameProperty
$byProcess = [Windows.Automation.AutomationElement]::ProcessIdProperty
$root = [Windows.Automation.AutomationElement]::RootElement
$limit = (Get-Date).AddSeconds($TimeoutSeconds)
$found = $null
while ((Get-Date) -lt $limit) {
    $app = if ($ProcessId -gt 0) { Get-Process -Id $ProcessId -ErrorAction SilentlyContinue } else {
        Get-Process -Name $ProcessName -ErrorAction SilentlyContinue | Select-Object -First 1
    }
    if ($app) {
        $cond = New-Object Windows.Automation.PropertyCondition -ArgumentList @($byProcess,[int]$app.Id)
        $window = $root.FindFirst([Windows.Automation.TreeScope]::Children,$cond)
        if (!$window -and $app.MainWindowHandle -ne [IntPtr]::Zero) {
            $window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        }
        if ($window) {
            $hwnd = [IntPtr]$window.Current.NativeWindowHandle
            if (!$Name) { $found = $window; break }
            $cond = New-Object Windows.Automation.PropertyCondition -ArgumentList @($byName,$Name)
            $found = $window.FindFirst($tree,$cond)
            if ($found) { break }
        }
    }
    Start-Sleep -Milliseconds 200
}
if (!$found -and $Action -ne 'tray') { throw "UI element not found: $Name" }

switch ($Action) {
    'inspect' {
        $elements = $found.FindAll($tree,[Windows.Automation.Condition]::TrueCondition)
        foreach ($element in $elements) {
            $current = $element.Current
            if ($current.Name) { "{0} [{1}] enabled={2}" -f $current.Name,$current.ControlType.ProgrammaticName,$current.IsEnabled }
        }
    }
    'key' {
        $found.SetFocus()
        Start-Sleep -Milliseconds 350
        $focused = [Windows.Automation.AutomationElement]::FocusedElement
        if(!$focused -or $focused.Current.ProcessId -ne $app.Id -or $focused.Current.Name -ne $Name){
            throw "Focus did not reach $Name"
        }
        [DesktopAwareness]::keybd_event(0x0d,0,0,[UIntPtr]::Zero)
        [DesktopAwareness]::keybd_event(0x0d,0,2,[UIntPtr]::Zero)
        "Activated $Name by keyboard"
    }
    'assert' {
        if (!$found.Current.IsEnabled) { throw "UI element is disabled: $Name" }
        "PASS visible UI $Name"
    }
    'expand' {
        $item = $found.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $item.Expand()
        "Expanded $Name"
    }
    { $_ -in 'invoke','click' } {
        $item=$null
        if($Action -eq 'invoke' -and $found.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$item)){
            $item.Invoke()
        } else {
            $area=$found.Current.BoundingRectangle
            if($area.IsEmpty -or $area.Width -le 1 -or $area.Height -le 1 -or $found.Current.IsOffscreen) {
                throw "Control cannot be clicked: $Name"
            }
            if($Action -ne 'click'){
                [DesktopAwareness]::SetWindowPos($hwnd,[IntPtr](-1),0,0,0,0,0x13) | Out-Null
                [DesktopAwareness]::SetForegroundWindow($hwnd) | Out-Null
            }
            try {
                Start-Sleep -Milliseconds 450
                $area=$found.Current.BoundingRectangle
                $x=[int]($area.X+$area.Width/2); $y=[int]($area.Y+$area.Height/2)
                $at=[Windows.Automation.AutomationElement]::FromPoint([Windows.Point]::new($x,$y))
                if(!$at -or $at.Current.ProcessId -ne $app.Id) {throw "Another window is covering $Name"}
                if($Action -eq 'click') {
                    $walker=[Windows.Automation.TreeWalker]::RawViewWalker
                    for($step=0; $at -and $step -lt 8 -and $at.Current.Name -ne $Name; $step++){$at=$walker.GetParent($at)}
                    if(!$at -or $at.Current.Name -ne $Name){throw "Pointer did not hit $Name"}
                }
                [DesktopAwareness]::SetCursorPos($x,$y) | Out-Null
                [DesktopAwareness]::mouse_event(0x02,0,0,0,[UIntPtr]::Zero)
                [DesktopAwareness]::mouse_event(0x04,0,0,0,[UIntPtr]::Zero)
            } finally {
                if($Action -ne 'click'){ [DesktopAwareness]::SetWindowPos($hwnd,[IntPtr](-2),0,0,0,0,0x13) | Out-Null }
            }
        }
        "Invoked $Name"
    }
    'select' {
        $item = $found.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern)
        $item.Select()
        "Selected $Name"
    }
    'text' {
        $item = $found.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
        $item.SetValue($Value)
        "Set $Name"
    }
    'close' {
        [DesktopAwareness]::PostMessage($hwnd,0x0010,[UIntPtr]::Zero,[IntPtr]::Zero) | Out-Null
        Start-Sleep -Milliseconds 500
        if ([DesktopAwareness]::IsWindowVisible($hwnd)) { throw 'Window did not hide' }
        if (!(Get-Process -Id $app.Id -ErrorAction SilentlyContinue)) { throw 'Desktop app exited instead of tray' }
        'PASS desktop closed to tray while process remained active'
    }
    'capture' {
        [DesktopAwareness]::SetWindowPos($hwnd,[IntPtr](-1),0,0,0,0,0x13) | Out-Null
        [DesktopAwareness]::SetForegroundWindow($hwnd) | Out-Null
        Start-Sleep -Milliseconds 300
        $area = New-Object 'DesktopAwareness+Rect'
        if ([DesktopAwareness]::DwmGetWindowAttribute($hwnd,9,[ref]$area,16) -ne 0) {
            [DesktopAwareness]::GetWindowRect($hwnd,[ref]$area) | Out-Null
        }
        $area.Left+=9; $area.Top+=2; $area.Right-=9; $area.Bottom-=3
        $width = $area.Right-$area.Left
        $height = $area.Bottom-$area.Top
        $bitmap = New-Object Drawing.Bitmap $width,$height
        $graphics=[Drawing.Graphics]::FromImage($bitmap)
        try {
            $graphics.CopyFromScreen($area.Left,$area.Top,0,0,$bitmap.Size)
            $bitmap.Save($Value,[Drawing.Imaging.ImageFormat]::Png)
        } finally {
            [DesktopAwareness]::SetWindowPos($hwnd,[IntPtr](-2),0,0,0,0,0x13) | Out-Null
            $graphics.Dispose()
            $bitmap.Dispose()
        }
        "Saved $width x $height"
    }
    'tray' {
        $taskbarHandle = [DesktopAwareness]::FindWindow('Shell_TrayWnd',$null)
        $taskbar = [Windows.Automation.AutomationElement]::FromHandle($taskbarHandle)
        $taskbar.FindAll($tree,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object {
            if ($_.Current.Name -match $Value) { $_.Current.Name }
        }
    }
}




