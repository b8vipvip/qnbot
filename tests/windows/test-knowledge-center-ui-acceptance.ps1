param(
    [ValidateSet('parent','child')][string]$Mode = 'parent',
    [int]$TargetPid = 0,
    [string]$ShopKey = '',
    [string]$Seller = '',
    [string]$Title = '',
    [string]$OriginalAnswer = '',
    [string]$UpdatedAnswer = '',
    [string]$BotAssembly = 'src\Bot\bin\x64\Release\Bot.exe',
    [string]$LogPath = ''
)
$ErrorActionPreference = 'Stop'
$BotAssembly = (Resolve-Path -LiteralPath $BotAssembly).Path
$bin = Split-Path $BotAssembly
# The test host is powershell.exe, not Bot.exe. Ensure its native DLL search path
# resolves the same x64 sqlite3.dll shipped beside the application's dependencies.
$nativeDependencyRoot = Join-Path (Get-Location) 'src\Bin'
$nativeSqlitePath = Join-Path $nativeDependencyRoot 'sqlite3.dll'
if (-not (Test-Path -LiteralPath $nativeSqlitePath -PathType Leaf)) {
    throw ('The bundled native SQLite dependency is missing: ' + $nativeSqlitePath)
}
$env:PATH = "$bin;$nativeDependencyRoot;$env:PATH"
Add-Type -Namespace QnBotNative -Name LibrarySearch -MemberDefinition @'
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    public static extern bool SetDllDirectory(string lpPathName);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetCursorPos(int X, int Y);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, System.UIntPtr dwExtraInfo);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(System.IntPtr hWnd, System.IntPtr hWndInsertAfter,
        int X, int Y, int cx, int cy, uint uFlags);
'@
if (-not [QnBotNative.LibrarySearch]::SetDllDirectory($nativeDependencyRoot)) {
    throw ('Unable to add the bundled native dependency directory. Win32Error=' + [Runtime.InteropServices.Marshal]::GetLastWin32Error())
}

if ($Mode -eq 'child') {
    [Reflection.Assembly]::LoadFrom((Join-Path $bin 'FlaUI.Core.dll')) | Out-Null
    [Reflection.Assembly]::LoadFrom((Join-Path $bin 'FlaUI.UIA3.dll')) | Out-Null
    $automation = New-Object FlaUI.UIA3.UIA3Automation
    try {
        $app = [FlaUI.Core.Application]::Attach($TargetPid)
        function Wait-ElementById($root, [string]$id, [int]$seconds = 30) {
            $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
            do {
                try {
                    $element = $root.FindFirstDescendant($id)
                    if ($null -ne $element) { return $element }
                } catch { }
                Start-Sleep -Milliseconds 250
            } while ([DateTime]::UtcNow -lt $deadline)
            throw ("Timed out waiting for UI AutomationId: " + $id)
        }
        function Get-AllVisibleWindows($application, $automation) {
            $items = New-Object System.Collections.ArrayList
            try {
                foreach ($item in $application.GetAllTopLevelWindows($automation)) {
                    if ($null -ne $item) { $null = $items.Add($item) }
                }
            } catch { }
            try {
                foreach ($item in $automation.GetDesktop().FindAllChildren()) {
                    if ($null -ne $item) { $null = $items.Add($item) }
                }
            } catch { }
            return @($items.ToArray())
        }
        function Get-WindowTitle($window) {
            try { return [string]$window.Title } catch { return [string]$window.Name }
        }
        function Wait-TopWindowById($application, $automation, [string]$id, [int]$seconds = 30) {
            $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
            do {
                $windows = @($application.GetAllTopLevelWindows($automation))
                $matches = @($windows | Where-Object {
                    $_.AutomationId -eq $id -and !$_.IsOffscreen -and $_.IsEnabled
                })
                if ($matches.Count -gt 0) { return $matches[0] }
                Start-Sleep -Milliseconds 250
            } while ([DateTime]::UtcNow -lt $deadline)
            $details = @($windows | ForEach-Object {
                "name=[" + $_.Name + "],id=[" + $_.AutomationId + "],offscreen=[" + $_.IsOffscreen + "],enabled=[" + $_.IsEnabled + "]"
            }) -join " | "
            throw ("Timed out waiting for visible top-level window: " + $id + "; candidates=" + $details)
        }
        function Find-OwnedWindowById($application, $automation, $ownerWindow, [string]$id) {
            # Owned WPF modal windows are not consistently returned by
            # Application.GetAllTopLevelWindows on hosted Windows runners.
            try {
                $owned = $ownerWindow.FindFirstDescendant($id)
                if ($null -ne $owned) { return $owned }
            } catch { }
            try {
                $desktop = $automation.GetDesktop()
                $owned = $desktop.FindFirstDescendant($id)
                if ($null -ne $owned) { return $owned }
            } catch { }
            try {
                foreach ($candidate in $application.GetAllTopLevelWindows($automation)) {
                    if ($null -ne $candidate -and $candidate.AutomationId -eq $id) {
                        return $candidate
                    }
                }
            } catch { }
            return $null
        }
        function Wait-OwnedWindowById($application, $automation, $ownerWindow,
            [string]$id, [int]$seconds = 30) {
            $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
            do {
                $candidate = Find-OwnedWindowById $application $automation $ownerWindow $id
                if ($null -ne $candidate -and !$candidate.IsOffscreen -and $candidate.IsEnabled) {
                    return $candidate
                }
                Start-Sleep -Milliseconds 250
            } while ([DateTime]::UtcNow -lt $deadline)
            $statusText = ''
            try {
                $status = $ownerWindow.FindFirstDescendant('KnowledgeV2.ImageKnowledge.Status')
                if ($null -ne $status) { $statusText = [string]$status.Name }
            } catch { }
            $windows = @(Get-AllVisibleWindows $application $automation | ForEach-Object {
                "name=[" + $_.Name + "],id=[" + $_.AutomationId + "],offscreen=[" + $_.IsOffscreen + "],enabled=[" + $_.IsEnabled + "]"
            }) -join " | "
            throw ("Timed out waiting for owned WPF window: " + $id + "; imageKnowledgeStatus=[" + $statusText + "]; visibleWindows=" + $windows)
        }
        function Activate-ButtonAndWaitForOwnedWindow($button, $application, $automation, $ownerWindow,
            [string]$id, [string]$actionLabel) {
            $button = Wait-Enabled $button
            $button.Focus()
            $invoke = $button.Patterns.Invoke
            if ($null -ne $invoke -and $invoke.IsSupported) {
                try {
                    $invoke.Pattern.Invoke()
                    [IO.File]::AppendAllText($LogPath, ("UIA InvokePattern: " + $actionLabel + [Environment]::NewLine))
                    try { return (Wait-OwnedWindowById $application $automation $ownerWindow $id 5) } catch { }
                } catch {
                    [IO.File]::AppendAllText($LogPath, ("UIA InvokePattern failed: " + $actionLabel + "; " + $_.Exception.Message + [Environment]::NewLine))
                }
            }
            try {
                $button.Click($true)
                [IO.File]::AppendAllText($LogPath, ("Pointer click fallback: " + $actionLabel + [Environment]::NewLine))
                return (Wait-OwnedWindowById $application $automation $ownerWindow $id 10)
            } catch {
                $ownerWindow.Focus()
                $button.FocusNative()
                [FlaUI.Core.Input.Keyboard]::Press([FlaUI.Core.WindowsAPI.VirtualKeyShort]::RETURN)
                [IO.File]::AppendAllText($LogPath, ("Native keyboard fallback: " + $actionLabel + [Environment]::NewLine))
                return (Wait-OwnedWindowById $application $automation $ownerWindow $id 10)
            }
        }
        function Move-WindowByCaption($window, [int]$deltaX, [int]$deltaY, [string]$label) {
            $bounds = $window.BoundingRectangle
            if ($bounds.Width -lt 180 -or $bounds.Height -lt 40) {
                throw ("Cannot drag " + $label + ": invalid window bounds " + $bounds)
            }
            $desktop = $automation.GetDesktop().BoundingRectangle
            # Stay in the native caption area, away from the system buttons.
            $startX = [int][Math]::Round($bounds.X + [Math]::Min(120, [Math]::Max(48, $bounds.Width * 0.3)))
            $startY = [int][Math]::Round($bounds.Y + 12)
            $targetX = [int][Math]::Max($desktop.Left + 8, [Math]::Min($desktop.Right - 8, $startX + $deltaX))
            $targetY = [int][Math]::Max($desktop.Top + 8, [Math]::Min($desktop.Bottom - 8, $startY + $deltaY))
            if ($targetX -eq $startX -and $targetY -eq $startY) {
                throw ("Cannot drag " + $label + ": no safe caption movement is available.")
            }
            if (-not [QnBotNative.LibrarySearch]::SetCursorPos($startX, $startY)) {
                throw ("Unable to position pointer on " + $label + " title bar. Win32Error=" + [Runtime.InteropServices.Marshal]::GetLastWin32Error())
            }
            [QnBotNative.LibrarySearch]::mouse_event([uint32]0x0002, [uint32]0, [uint32]0, [uint32]0, [UIntPtr]::Zero)
            try {
                Start-Sleep -Milliseconds 120
                if (-not [QnBotNative.LibrarySearch]::SetCursorPos($targetX, $targetY)) {
                    throw ("Unable to drag " + $label + " title bar. Win32Error=" + [Runtime.InteropServices.Marshal]::GetLastWin32Error())
                }
                Start-Sleep -Milliseconds 180
            } finally {
                [QnBotNative.LibrarySearch]::mouse_event([uint32]0x0004, [uint32]0, [uint32]0, [uint32]0, [UIntPtr]::Zero)
            }
            Start-Sleep -Milliseconds 250
        }
        function Assert-ScrollPatternMoves($element, [string]$axis, [string]$label) {
            $pattern = $element.Patterns.Scroll.Pattern
            if ($axis -eq 'Vertical') {
                if (-not $pattern.VerticallyScrollable) {
                    throw ($label + " does not expose a usable vertical scrollbar.")
                }
                $before = [double]$pattern.VerticalScrollPercent
                $pattern.Scroll(
                    [FlaUI.Core.Definitions.ScrollAmount]::NoAmount,
                    [FlaUI.Core.Definitions.ScrollAmount]::LargeIncrement)
                Start-Sleep -Milliseconds 180
                $after = [double]$pattern.VerticalScrollPercent
                if ($after -le $before) {
                    throw ($label + " vertical scrollbar did not advance. Before=" + $before + "; after=" + $after)
                }
                $pattern.Scroll(
                    [FlaUI.Core.Definitions.ScrollAmount]::NoAmount,
                    [FlaUI.Core.Definitions.ScrollAmount]::LargeDecrement)
                return
            }
            if ($axis -eq 'Horizontal') {
                if (-not $pattern.HorizontallyScrollable) {
                    throw ($label + " does not expose a usable horizontal scrollbar.")
                }
                $before = [double]$pattern.HorizontalScrollPercent
                $pattern.Scroll(
                    [FlaUI.Core.Definitions.ScrollAmount]::LargeIncrement,
                    [FlaUI.Core.Definitions.ScrollAmount]::NoAmount)
                Start-Sleep -Milliseconds 180
                $after = [double]$pattern.HorizontalScrollPercent
                if ($after -le $before) {
                    throw ($label + " horizontal scrollbar did not advance. Before=" + $before + "; after=" + $after)
                }
                $pattern.Scroll(
                    [FlaUI.Core.Definitions.ScrollAmount]::LargeDecrement,
                    [FlaUI.Core.Definitions.ScrollAmount]::NoAmount)
                return
            }
            throw ("Unsupported scroll axis: " + $axis)
        }
        function Assert-ScrollBarThumbDragMoves($element, [string]$axis, [string]$label) {
            $pattern = $element.Patterns.Scroll.Pattern
            if ($axis -eq 'Vertical') {
                if (-not $pattern.VerticallyScrollable) { throw ($label + " has no vertical scrollbar to drag.") }
                $before = [double]$pattern.VerticalScrollPercent
                $viewSize = [double]$pattern.VerticalViewSize
            } elseif ($axis -eq 'Horizontal') {
                if (-not $pattern.HorizontallyScrollable) { throw ($label + " has no horizontal scrollbar to drag.") }
                $before = [double]$pattern.HorizontalScrollPercent
                $viewSize = [double]$pattern.HorizontalViewSize
            } else {
                throw ("Unsupported scrollbar drag axis: " + $axis)
            }
            $targetPercent = if ($before -lt 55) { [Math]::Min(95.0, $before + 35.0) } else { [Math]::Max(5.0, $before - 35.0) }
            $expectIncrease = $targetPercent -gt $before

            # Use the actual ScrollBar control bounds, not the WPF Thumb peer.
            # On hosted Windows, the Thumb automation peer can report a hit-test
            # rectangle that is not the native draggable thumb. Derive the thumb
            # center from the real ScrollBar track and UIA ViewSize/ScrollPercent.
            $scrollBarType = [FlaUI.Core.Definitions.ControlType]::ScrollBar
            $descendants = @($element.FindAllDescendants())
            $bars = @($descendants | Where-Object {
                $_.ControlType -eq $scrollBarType -and !$_.IsOffscreen
            })
            $bar = $null
            foreach ($candidate in $bars) {
                $candidateBounds = $candidate.BoundingRectangle
                if (($axis -eq 'Vertical' -and $candidateBounds.Height -gt $candidateBounds.Width) -or
                    ($axis -eq 'Horizontal' -and $candidateBounds.Width -gt $candidateBounds.Height)) {
                    $bar = $candidate
                    break
                }
            }

            if ($null -ne $bar) {
                $trackBounds = $bar.BoundingRectangle
                $dragSource = 'UIA ScrollBar bounds'
                $margin = [Math]::Max(4.0, [Math]::Min(16.0,
                    $(if ($axis -eq 'Vertical') { $trackBounds.Height * 0.08 } else { $trackBounds.Width * 0.08 })))
                if ($axis -eq 'Vertical') {
                    $trackStart = $trackBounds.Top + $margin
                    $trackEnd = $trackBounds.Bottom - $margin
                } else {
                    $trackStart = $trackBounds.Left + $margin
                    $trackEnd = $trackBounds.Right - $margin
                }
            } else {
                # Fallback for themes that omit ScrollBar peers from the UIA tree.
                $trackBounds = $element.BoundingRectangle
                $dragSource = 'ScrollViewer viewport geometry'
                if ($axis -eq 'Vertical') {
                    $trackStart = $trackBounds.Top + 16
                    $trackEnd = $trackBounds.Bottom - $(if ($pattern.HorizontallyScrollable) { 32 } else { 16 })
                } else {
                    $trackStart = $trackBounds.Left + 16
                    $trackEnd = $trackBounds.Right - $(if ($pattern.VerticallyScrollable) { 32 } else { 16 })
                }
            }

            $trackLength = $trackEnd - $trackStart
            if ($trackLength -lt 40) {
                throw ($label + " " + $axis + " scrollbar has an invalid track. Bounds=" + $trackBounds)
            }
            $thumbLength = [Math]::Max(18.0, [Math]::Min($trackLength - 12.0, $trackLength * $viewSize / 100.0))
            $travel = $trackLength - $thumbLength
            if ($travel -lt 8) {
                throw ($label + " " + $axis + " scrollbar thumb has no usable travel. Track=" + $trackLength + "; viewSize=" + $viewSize)
            }
            $startCoordinate = $trackStart + $thumbLength / 2 + $travel * $before / 100.0
            $targetCoordinate = $trackStart + $thumbLength / 2 + $travel * $targetPercent / 100.0
            if ($axis -eq 'Vertical') {
                $startX = if ($null -ne $bar) {
                    [int][Math]::Round($trackBounds.Left + $trackBounds.Width / 2)
                } else {
                    [int][Math]::Round($trackBounds.Right - 8)
                }
                $targetX = $startX
                $startY = [int][Math]::Round($startCoordinate)
                $targetY = [int][Math]::Round($targetCoordinate)
            } else {
                $startX = [int][Math]::Round($startCoordinate)
                $targetX = [int][Math]::Round($targetCoordinate)
                $startY = if ($null -ne $bar) {
                    [int][Math]::Round($trackBounds.Top + $trackBounds.Height / 2)
                } else {
                    [int][Math]::Round($trackBounds.Bottom - 8)
                }
                $targetY = $startY
            }

            [IO.File]::AppendAllText($LogPath, ($label + " " + $axis + " mouse-drag geometry: source=" + $dragSource +
                "; track=" + $trackBounds + "; viewSize=" + $viewSize + "; before=" + $before +
                "; start=(" + $startX + "," + $startY + "); target=(" + $targetX + "," + $targetY + ")" + [Environment]::NewLine))
            if (-not [QnBotNative.LibrarySearch]::SetCursorPos($startX, $startY)) {
                throw ("Unable to position pointer on " + $label + " " + $axis + " scrollbar thumb. Win32Error=" + [Runtime.InteropServices.Marshal]::GetLastWin32Error())
            }
            [QnBotNative.LibrarySearch]::mouse_event([uint32]0x0002, [uint32]0, [uint32]0, [uint32]0, [UIntPtr]::Zero)
            try {
                Start-Sleep -Milliseconds 100
                for ($step = 1; $step -le 5; $step++) {
                    $ratio = $step / 5.0
                    $x = [int][Math]::Round($startX + ($targetX - $startX) * $ratio)
                    $y = [int][Math]::Round($startY + ($targetY - $startY) * $ratio)
                    if (-not [QnBotNative.LibrarySearch]::SetCursorPos($x, $y)) {
                        throw ("Unable to drag " + $label + " " + $axis + " scrollbar thumb. Win32Error=" + [Runtime.InteropServices.Marshal]::GetLastWin32Error())
                    }
                    Start-Sleep -Milliseconds 55
                }
            } finally {
                [QnBotNative.LibrarySearch]::mouse_event([uint32]0x0004, [uint32]0, [uint32]0, [uint32]0, [UIntPtr]::Zero)
            }
            Start-Sleep -Milliseconds 250
            $after = if ($axis -eq 'Vertical') {
                [double]$pattern.VerticalScrollPercent
            } else {
                [double]$pattern.HorizontalScrollPercent
            }
            if (($expectIncrease -and $after -le $before + 3) -or
                (!$expectIncrease -and $after -ge $before - 3)) {
                throw ($label + " " + $axis + " scrollbar did not move content after a real mouse drag. Before=" + $before +
                    "; after=" + $after + "; source=" + $dragSource + "; track=" + $trackBounds +
                    "; start=(" + $startX + "," + $startY + "); target=(" + $targetX + "," + $targetY + ")")
            }
            [IO.File]::AppendAllText($LogPath, ($label + " " + $axis + " scrollbar moved by real mouse drag (" + $dragSource +
                "): before=" + $before + "; after=" + $after + [Environment]::NewLine))
        }
        function Wait-OwnedDiscardDialog($application, $automation, $ownerWindow, $editorWindow, [int]$processId) {
            $id = 'KnowledgeV2.Editor.DiscardDialog'
            $deadline = [DateTime]::UtcNow.AddSeconds(30)
            $lastSameProcessWindows = @()
            do {
                $candidates = @(Get-AllVisibleWindows $application $automation)
                foreach ($root in @($editorWindow,$ownerWindow)) {
                    try {
                        $owned = $root.FindFirstDescendant($id)
                        if ($null -ne $owned) { $candidates += $owned }
                    } catch { }
                }
                $lastSameProcessWindows = @()
                foreach ($candidate in $candidates) {
                    try {
                        if ($null -eq $candidate -or $candidate.Properties.ProcessId.Value -ne $processId) { continue }
                        $lastSameProcessWindows += ('id=[' + $candidate.AutomationId + '],offscreen=[' + $candidate.IsOffscreen + '],enabled=[' + $candidate.IsEnabled + ']')
                        if ($candidate.AutomationId -eq $id -and !$candidate.IsOffscreen -and $candidate.IsEnabled) {
                            return $candidate
                        }
                    } catch { }
                }
                Start-Sleep -Milliseconds 250
            } while ([DateTime]::UtcNow -lt $deadline)
            throw ("Timed out waiting for the owned discard dialog; same-process candidates=" + ($lastSameProcessWindows -join ' | '))
        }
        function Wait-TopWindowByName($application, $automation, [string]$name, [int]$seconds = 30) {
            $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
            do {
                $windows = Get-AllVisibleWindows $application $automation
                $window = @($windows | Where-Object {
                    (Get-WindowTitle $_) -eq $name -or $_.Name -eq $name
                } | Select-Object -First 1)[0]
                if ($null -ne $window) { return $window }
                Start-Sleep -Milliseconds 250
            } while ([DateTime]::UtcNow -lt $deadline)
            $visible = @($windows | ForEach-Object {
                "title=[" + (Get-WindowTitle $_) + "],name=[" + $_.Name + "],automationId=[" + $_.AutomationId + "]"
            }) -join " | "
            throw ("Timed out waiting for top-level window name: " + $name + "; visibleWindows=" + $visible)
        }
        function Find-EditorWindow($application, $automation, $ownerWindow, [string]$id = 'KnowledgeV2.Editor.Window') {
            # WPF owned modal windows may be surfaced under the owner UIA tree
            # rather than as a separate top-level process window on hosted runners.
            try {
                $editor = $ownerWindow.FindFirstDescendant($id)
                if ($null -ne $editor) { return $editor }
            } catch { }
            try {
                foreach ($candidate in $application.GetAllTopLevelWindows($automation)) {
                    if ($null -ne $candidate -and $candidate.AutomationId -eq $id) {
                        return $candidate
                    }
                }
            } catch { }
            try {
                $desktop = $automation.GetDesktop()
                $editor = $desktop.FindFirstDescendant($id)
                if ($null -ne $editor) { return $editor }
            } catch { }
            return $null
        }
        function Wait-EditorWindow($application, $automation, $ownerWindow, [int]$seconds = 30, [string]$id = 'KnowledgeV2.Editor.Window') {
            $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
            do {
                $editor = Find-EditorWindow $application $automation $ownerWindow $id
                if ($null -ne $editor) { return $editor }
                Start-Sleep -Milliseconds 250
            } while ([DateTime]::UtcNow -lt $deadline)
            $visible = @(Get-AllVisibleWindows $application $automation | ForEach-Object {
                "title=[" + (Get-WindowTitle $_) + "],name=[" + $_.Name + "],automationId=[" + $_.AutomationId + "]"
            }) -join " | "
            throw ("Timed out waiting for " + $id + " in the owner/desktop UIA tree; visibleWindows=" + $visible)
        }
        function Wait-EditorClosed($application, $automation, $ownerWindow, [int]$seconds = 30, [string]$id = 'KnowledgeV2.Editor.Window') {
            $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
            do {
                $editor = Find-EditorWindow $application $automation $ownerWindow $id
                if ($null -eq $editor) { return }
                Start-Sleep -Milliseconds 250
            } while ([DateTime]::UtcNow -lt $deadline)
            throw 'Knowledge editor did not close after the requested action.'
        }
        function Wait-Enabled($element, [int]$seconds = 30) {
            $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
            do {
                if ($null -ne $element -and $element.IsEnabled) { return $element }
                Start-Sleep -Milliseconds 250
            } while ([DateTime]::UtcNow -lt $deadline)
            throw 'Timed out waiting for a UI control to become enabled.'
        }
        function Activate-EditorButton($button, $application, $automation, $ownerWindow, [string]$actionLabel, [string]$id = 'KnowledgeV2.Editor.Window') {
            $button = Wait-Enabled $button
            $button.Focus()
            $editor = $null
            $invoke = $button.Patterns.Invoke
            if ($null -ne $invoke -and $invoke.IsSupported) {
                $invoke.Pattern.Invoke()
                [IO.File]::AppendAllText($LogPath, ("UIA InvokePattern: " + $actionLabel + [Environment]::NewLine))
                $deadline = [DateTime]::UtcNow.AddSeconds(2)
                do {
                    $editor = Find-EditorWindow $application $automation $ownerWindow $id
                    if ($null -ne $editor) { return $editor }
                    Start-Sleep -Milliseconds 200
                } while ([DateTime]::UtcNow -lt $deadline)
            }
            $button.Click($true)
            [IO.File]::AppendAllText($LogPath, ("Pointer click fallback: " + $actionLabel + [Environment]::NewLine))
            $deadline = [DateTime]::UtcNow.AddSeconds(2)
            do {
                $editor = Find-EditorWindow $application $automation $ownerWindow $id
                if ($null -ne $editor) { return $editor }
                Start-Sleep -Milliseconds 200
            } while ([DateTime]::UtcNow -lt $deadline)
            $ownerWindow.Focus()
            $button.FocusNative()
            [FlaUI.Core.Input.Keyboard]::Press([FlaUI.Core.WindowsAPI.VirtualKeyShort]::RETURN)
            [IO.File]::AppendAllText($LogPath, ("Native keyboard fallback: " + $actionLabel + [Environment]::NewLine))
            try { return (Wait-EditorWindow $application $automation $ownerWindow 5 $id) }
            catch { throw ("Editor did not open after " + $actionLabel + ": " + $_.Exception.Message) }
        }
        function Activate-ButtonAndWaitForEditorClosed($button, $application, $automation, $ownerWindow,
            [string]$actionLabel) {
            $button = Wait-Enabled $button
            $button.Focus()
            $invoke = $button.Patterns.Invoke
            if ($null -ne $invoke -and $invoke.IsSupported) {
                try {
                    $invoke.Pattern.Invoke()
                    try { Wait-EditorClosed $application $automation $ownerWindow 2; return } catch { }
                } catch { }
            }
            try {
                $button.Click($true)
                try { Wait-EditorClosed $application $automation $ownerWindow 2; return } catch { }
            } catch { }
            $ownerWindow.Focus()
            $button.FocusNative()
            [FlaUI.Core.Input.Keyboard]::Press([FlaUI.Core.WindowsAPI.VirtualKeyShort]::RETURN)
            try { Wait-EditorClosed $application $automation $ownerWindow 10; return }
            catch { throw ("Editor did not close after " + $actionLabel + ": " + $_.Exception.Message) }
        }
        function Set-Value($element, [string]$value) {
            $element.Patterns.Value.Pattern.SetValue($value)
        }
        function Get-Value($element) {
            return [string]$element.Patterns.Value.Pattern.Value
        }
        $window = Wait-TopWindowById $app $automation 'KnowledgeCenterV2.Window' 90
        $nav = Wait-ElementById $window 'KnowledgeCenterV2.Navigation'
        $knowledgeNav = $nav.FindFirstDescendant($automation.ConditionFactory.ByName('知识管理'))
        if ($null -eq $knowledgeNav) { throw 'Knowledge base navigation item was not exposed to UI Automation.' }
        $knowledgeNav.Click()
        $tabs = Wait-ElementById $window 'KnowledgeCenterV2.HubTabs'
        $recordsTab = $tabs.FindFirstDescendant($automation.ConditionFactory.ByName('文本知识'))
        if ($null -eq $recordsTab) { throw 'Knowledge records tab was not exposed to UI Automation.' }
        $recordsTab.Click()

        $add = Wait-Enabled (Wait-ElementById $window 'KnowledgeV2.Records.Add')
        $addInfo = "name=[" + $add.Name + "],id=[" + $add.AutomationId + "],offscreen=[" + $add.IsOffscreen + "],enabled=[" + $add.IsEnabled + "],type=[" + $add.ControlType + "],bounds=[" + $add.BoundingRectangle + "]"
        [IO.File]::AppendAllText($LogPath, ("Before add action: " + $addInfo + [Environment]::NewLine))
        $editor = Activate-EditorButton $add $app $automation $window 'create knowledge'
        Set-Value (Wait-ElementById $editor 'KnowledgeV2.Editor.Title') $Title
        Set-Value (Wait-ElementById $editor 'KnowledgeV2.Editor.Answer') $OriginalAnswer
        (Wait-Enabled (Wait-ElementById $editor 'KnowledgeV2.Editor.Save')).Click()
        Wait-EditorClosed $app $automation $window

        $search = Wait-Enabled (Wait-ElementById $window 'KnowledgeV2.Records.Search')
        Set-Value $search $Title
        (Wait-Enabled (Wait-ElementById $window 'KnowledgeV2.Records.SearchButton')).Click()
        $edit = Wait-Enabled (Wait-ElementById $window 'KnowledgeV2.Records.EditRow')
        $editor = Activate-EditorButton $edit $app $automation $window 'edit knowledge'
        $answer = Wait-ElementById $editor 'KnowledgeV2.Editor.Answer'
        Set-Value $answer '这条修改将被取消，不应写入文本知识。'
        $cancel = Wait-Enabled (Wait-ElementById $editor 'KnowledgeV2.Editor.Cancel')
        $cancelInfo = "name=[" + $cancel.Name + "],id=[" + $cancel.AutomationId + "],offscreen=[" + $cancel.IsOffscreen + "],enabled=[" + $cancel.IsEnabled + "],bounds=[" + $cancel.BoundingRectangle + "]"
        [IO.File]::AppendAllText($LogPath, ("Before cancel action: " + $cancelInfo + [Environment]::NewLine))
        if ($cancel.IsOffscreen) { throw ("Knowledge editor cancel button is offscreen: " + $cancelInfo) }
        $cancelInvoke = $cancel.Patterns.Invoke
        if ($null -ne $cancelInvoke -and $cancelInvoke.IsSupported) {
            $cancelInvoke.Pattern.Invoke()
            [IO.File]::AppendAllText($LogPath, ("UIA InvokePattern: open discard dialog" + [Environment]::NewLine))
        } else {
            $editor.Focus()
            $cancel.Click($true)
            [IO.File]::AppendAllText($LogPath, ("Pointer click: open discard dialog" + [Environment]::NewLine))
        }
        $confirm = Wait-OwnedDiscardDialog $app $automation $window $editor $TargetPid
        $yes = Wait-Enabled (Wait-ElementById $confirm 'KnowledgeV2.Editor.Discard.Confirm')
        Activate-ButtonAndWaitForEditorClosed $yes $app $automation $window 'confirm discard edit'
        Wait-EditorClosed $app $automation $window

        $edit = Wait-Enabled (Wait-ElementById $window 'KnowledgeV2.Records.EditRow')
        $editor = Activate-EditorButton $edit $app $automation $window 'edit knowledge'
        $answer = Wait-ElementById $editor 'KnowledgeV2.Editor.Answer'
        $afterCancel = Get-Value $answer
        if ($afterCancel -ne $OriginalAnswer) {
            throw ('Cancel persisted an unintended edit. Expected=' + $OriginalAnswer + '; actual=' + $afterCancel)
        }
        Set-Value $answer $UpdatedAnswer
        (Wait-Enabled (Wait-ElementById $editor 'KnowledgeV2.Editor.Save')).Click()
        Wait-EditorClosed $app $automation $window

        $edit = Wait-Enabled (Wait-ElementById $window 'KnowledgeV2.Records.EditRow')
        $editor = Activate-EditorButton $edit $app $automation $window 'edit knowledge'
        $persisted = Get-Value (Wait-ElementById $editor 'KnowledgeV2.Editor.Answer')
        if ($persisted -ne $UpdatedAnswer) {
            throw ('Saved edit did not persist. Expected=' + $UpdatedAnswer + '; actual=' + $persisted)
        }
        if ($editor.AutomationId -ne 'KnowledgeV2.Editor.Window' -or $editor.Properties.ProcessId.Value -ne $TargetPid) {
            throw 'Cannot close the editor: its automation identity no longer matches the test process.'
        }
        $editorWindow = [FlaUI.Core.AutomationElements.Window]::new($editor.FrameworkAutomationElement)
        $editorWindow.Close()
        Wait-EditorClosed $app $automation $window

        # Exercise the new strategy history surface against the same isolated shop.
        # The empty-history case must still open a readable list without mutation.
        $strategyButton = Wait-Enabled (Wait-ElementById $window 'KnowledgeV2.Records.ShopStrategy')
        $strategyButton.Click()
        $strategyWindow = Wait-OwnedWindowById $app $automation $window 'KnowledgeV2.Strategy.Window' 15
        $strategyStatus = Wait-ElementById $strategyWindow 'KnowledgeV2.Strategy.SyncStatus'
        if ($strategyStatus.IsOffscreen -or ([string]$strategyStatus.Name) -notlike '策略云同步：*') {
            throw 'Strategy sync status is not visible or readable.'
        }
        $refreshStrategyStatus = Wait-Enabled (Wait-ElementById $strategyWindow 'KnowledgeV2.Strategy.RefreshSyncStatus')
        $refreshStrategyStatus.Click()
        if (([string]$strategyStatus.Name) -notlike '策略云同步：*') { throw 'Strategy sync status refresh did not render.' }
        [IO.File]::AppendAllText($LogPath, ('Strategy sync status visible and refreshable' + [Environment]::NewLine))
        $historyButton = Wait-Enabled (Wait-ElementById $strategyWindow 'KnowledgeV2.Strategy.History')
        $historyButton.Click()
        $historyWindow = Wait-OwnedWindowById $app $automation $strategyWindow 'KnowledgeV2.Strategy.HistoryWindow' 15
        $historyList = Wait-ElementById $historyWindow 'KnowledgeV2.Strategy.HistoryList'
        if ($historyList.IsOffscreen) { throw 'Strategy history list is not visible.' }
        [IO.File]::AppendAllText($LogPath, ('Strategy history window opened; initial history rows=' + $historyList.FindAllChildren().Count + [Environment]::NewLine))
        $historyWindowWrapper = [FlaUI.Core.AutomationElements.Window]::new($historyWindow.FrameworkAutomationElement)
        $historyWindowWrapper.Close()
        $strategyClose = Wait-Enabled (Wait-ElementById $strategyWindow 'KnowledgeV2.Strategy.Close')
        $strategyClose.Click()
        Start-Sleep -Milliseconds 180

        $tabCandidates = @($tabs.FindAllDescendants($automation.ConditionFactory.ByName('图片知识')) | Where-Object {
            $_.ControlType -eq [FlaUI.Core.Definitions.ControlType]::TabItem
        })
        if ($tabCandidates.Count -ne 1) { throw 'Expected one Image Knowledge tab in UI Automation.' }
        $imageTab = Wait-Enabled $tabCandidates[0]
        $imageTabSelection = $imageTab.Patterns.SelectionItem
        if ($null -eq $imageTabSelection -or !$imageTabSelection.IsSupported) {
            throw 'Image Knowledge tab does not expose the SelectionItem pattern.'
        }
        $imageTabSelection.Pattern.Select()
        $imageGrid = Wait-ElementById $window 'KnowledgeV2.ImageKnowledge.Grid'
        $imageSearch = Wait-ElementById $window 'KnowledgeV2.ImageKnowledge.Search'
        $imageStatus = Wait-ElementById $window 'KnowledgeV2.ImageKnowledge.Status'
        if ($imageGrid.IsOffscreen -or $imageSearch.IsOffscreen) { throw 'Image Knowledge controls are not visible after selecting the tab.' }

        # Wait until the asynchronously loaded fixture row is present before
        # invoking its actual row command. This prevents clicking an empty or
        # recycled DataGrid template during the initial load.
        $imageLoadDeadline = [DateTime]::UtcNow.AddSeconds(30)
        do {
            $imageStatusText = [string]$imageStatus.Name
            if ($imageStatusText -match '共\s*1\s*条图片知识') { break }
            Start-Sleep -Milliseconds 250
        } while ([DateTime]::UtcNow -lt $imageLoadDeadline)
        if ($imageStatusText -notmatch '共\s*1\s*条图片知识') {
            throw ('Image knowledge fixture did not finish loading exactly one row: ' + $imageStatusText)
        }

        # The list-level preview is modeless: the owner list must remain interactive.
        $imageViewButton = Wait-Enabled (Wait-ElementById $imageGrid 'KnowledgeV2.ImageKnowledge.ViewOriginal')
        $previewWindow = Activate-ButtonAndWaitForOwnedWindow $imageViewButton $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 'open modeless original image preview'
        $previewImage = Wait-ElementById $previewWindow 'KnowledgeV2.ImageKnowledge.PreviewImage'
        $previewBounds = $previewImage.BoundingRectangle
        if ($previewImage.IsOffscreen -or $previewBounds.Width -le 0 -or $previewBounds.Height -le 0) {
            throw 'Original image preview window opened without a visible decoded image.'
        }
        $imageEditButtonWhilePreviewOpen = Wait-Enabled (Wait-ElementById $imageGrid 'KnowledgeV2.ImageKnowledge.Edit')
        if ($imageEditButtonWhilePreviewOpen.IsOffscreen) {
            throw 'Image knowledge list is not interactive while the modeless preview is open.'
        }
        $originalListPreviewHandle = [int]$previewWindow.Properties.NativeWindowHandle.Value
        [IO.File]::AppendAllText($LogPath, ('Original image preview decoded (modeless): ' + $previewBounds.Width + 'x' + $previewBounds.Height + [Environment]::NewLine))

        # Match the user's actual sequence: open the list's original-image
        # preview first, then open the editor without closing or recreating it.
        $imageEditorId = 'KnowledgeV2.ImageKnowledge.Editor.Window'
        $imageEditButton = Wait-Enabled (Wait-ElementById $imageGrid 'KnowledgeV2.ImageKnowledge.Edit')
        $imageEditor = Activate-EditorButton $imageEditButton $app $automation $window 'edit image knowledge' $imageEditorId
        $editorPreview = Wait-OwnedWindowById $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 10
        $editorPreviewHandle = [int]$editorPreview.Properties.NativeWindowHandle.Value
        if ($editorPreviewHandle -ne $originalListPreviewHandle) {
            throw ('Opening the image editor closed or recreated the already-open list preview. Before=' + $originalListPreviewHandle + '; after=' + $editorPreviewHandle)
        }
        $editorPreviewImage = Wait-ElementById $editorPreview 'KnowledgeV2.ImageKnowledge.PreviewImage'
        if ($editorPreviewImage.IsOffscreen) { throw 'The original list preview was not visible after opening the editor.' }
        [IO.File]::AppendAllText($LogPath, ('Original list preview remains open after editor opened (same HWND): ' + $editorPreviewHandle + [Environment]::NewLine))

        # The editor's own "view original" action must reuse that same preview
        # rather than closing/recreating it under a different WPF owner.
        $editorPreviewButton = Wait-Enabled (Wait-ElementById $imageEditor 'KnowledgeV2.ImageKnowledge.Editor.ViewOriginal')
        $editorPreview = Activate-ButtonAndWaitForOwnedWindow $editorPreviewButton $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 'reuse existing list preview from editor'
        $editorPreviewHandle = [int]$editorPreview.Properties.NativeWindowHandle.Value
        if ($editorPreviewHandle -ne $originalListPreviewHandle) {
            throw ('Editor view-original action closed or recreated the list preview. Before=' + $originalListPreviewHandle + '; after=' + $editorPreviewHandle)
        }
        [IO.File]::AppendAllText($LogPath, ('Editor view-original action reused the same preview HWND: ' + $editorPreviewHandle + [Environment]::NewLine))

        $imageHitInfo = Wait-ElementById $imageEditor 'KnowledgeV2.ImageKnowledge.HitInfo'
        $rawHitInfo = "第一组   关键词一  关键词二" + [Environment]::NewLine + "第二组  关键词三"
        $expectedHitInfo = "第一组|关键词一|关键词二" + [Environment]::NewLine + "第二组|关键词三"
        Set-Value $imageHitInfo $rawHitInfo
        (Wait-Enabled (Wait-ElementById $imageEditor 'KnowledgeV2.ImageKnowledge.NormalizeHitInfo')).Click()
        $organizedHitInfo = Get-Value $imageHitInfo
        if ($organizedHitInfo -ne $expectedHitInfo) {
            throw ('Hit info auto-organize did not preserve line-based OR rules. Expected=[' + $expectedHitInfo + ']; actual=[' + $organizedHitInfo + ']')
        }

        # The preview above is still the original list-owned modeless window.
        # Keep it open while exercising the editor and its independent scrollbars.

        # Both windows use their native title bars: moving the preview must
        # not require an extra content strip, and the editor remains movable too.
        # First shrink the editor to its supported minimum so its own ScrollViewer
        # has real overflow and can be exercised while the preview is open.
        $editorBoundsBeforeResize = $imageEditor.BoundingRectangle
        $editorHandle = [IntPtr]([int]$imageEditor.Properties.NativeWindowHandle.Value)
        if ($editorHandle -eq [IntPtr]::Zero) { throw 'Image editor did not expose a native window handle.' }
        $resizeFlags = [uint32](0x0004 -bor 0x0010) # SWP_NOZORDER | SWP_NOACTIVATE
        if (-not [QnBotNative.LibrarySearch]::SetWindowPos(
            $editorHandle, [IntPtr]::Zero,
            [int]$editorBoundsBeforeResize.X, [int]$editorBoundsBeforeResize.Y,
            [int]$editorBoundsBeforeResize.Width, 620, $resizeFlags)) {
            throw ('Unable to resize image editor for scrollbar acceptance. Win32Error=' + [Runtime.InteropServices.Marshal]::GetLastWin32Error())
        }
        Start-Sleep -Milliseconds 350
        $imageEditor = Wait-OwnedWindowById $app $automation $window $imageEditorId 10
        $editorScrollViewer = Wait-ElementById $imageEditor 'KnowledgeV2.ImageKnowledge.Editor.ScrollViewer'
        $editorPreview = Wait-OwnedWindowById $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 10
        $editorScrollBounds = $editorScrollViewer.BoundingRectangle
        $previewBoundsForEditorScroll = $editorPreview.BoundingRectangle
        $desktopBoundsForEditorScroll = $automation.GetDesktop().BoundingRectangle
        if ($previewBoundsForEditorScroll.Right -ge $editorScrollBounds.Right - 8) {
            # On the narrow hosted desktop the preview is intentionally placed
            # over the editor's right edge. Move it aside while keeping both
            # modeless windows open so the editor's native scrollbar is exposed
            # to a real pointer drag rather than hidden underneath the preview.
            $previewHandleForEditorScroll = [IntPtr]([int]$editorPreview.Properties.NativeWindowHandle.Value)
            if ($previewHandleForEditorScroll -eq [IntPtr]::Zero) {
                throw 'Image preview did not expose a native window handle for independent repositioning.'
            }
            if (-not [QnBotNative.LibrarySearch]::SetWindowPos(
                $previewHandleForEditorScroll, [IntPtr]::Zero,
                [int]($desktopBoundsForEditorScroll.Left + 8),
                [int]($desktopBoundsForEditorScroll.Top + 8),
                [int]$previewBoundsForEditorScroll.Width,
                [int]$previewBoundsForEditorScroll.Height, $resizeFlags)) {
                throw ('Unable to move image preview aside while keeping both windows open. Win32Error=' + [Runtime.InteropServices.Marshal]::GetLastWin32Error())
            }
            Start-Sleep -Milliseconds 300
            $editorPreview = Wait-OwnedWindowById $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 10
            $previewBoundsForEditorScroll = $editorPreview.BoundingRectangle
        }
        if ($previewBoundsForEditorScroll.Right -ge $editorScrollBounds.Right - 8) {
            throw ('Image preview still covers the editor scrollbar after repositioning. Preview=' + $previewBoundsForEditorScroll + '; editorScroll=' + $editorScrollBounds)
        }
        [IO.File]::AppendAllText($LogPath, ('Both image windows remain open; preview moved aside to expose editor scrollbar: preview=' + $previewBoundsForEditorScroll + '; editorScroll=' + $editorScrollBounds + [Environment]::NewLine))
        Assert-ScrollPatternMoves $editorScrollViewer 'Vertical' 'Image knowledge editor'
        Assert-ScrollBarThumbDragMoves $editorScrollViewer 'Vertical' 'Image knowledge editor'
        [IO.File]::AppendAllText($LogPath, ('Image editor vertical scrollbar works: ' + $editorScrollViewer.BoundingRectangle + [Environment]::NewLine))

        $editorPreview = Wait-OwnedWindowById $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 10
        $editorPreviewImage = Wait-ElementById $editorPreview 'KnowledgeV2.ImageKnowledge.PreviewImage'
        if ($editorPreviewImage.IsOffscreen) { throw 'Editor-owned original image preview is not visible.' }
        $previewScrollViewer = Wait-ElementById $editorPreview 'KnowledgeV2.ImageKnowledge.Preview.ScrollViewer'
        Assert-ScrollPatternMoves $previewScrollViewer 'Horizontal' 'Image preview'
        Assert-ScrollPatternMoves $previewScrollViewer 'Vertical' 'Image preview'
        Assert-ScrollBarThumbDragMoves $previewScrollViewer 'Horizontal' 'Image preview'
        Assert-ScrollBarThumbDragMoves $previewScrollViewer 'Vertical' 'Image preview'
        [IO.File]::AppendAllText($LogPath, ('Image preview horizontal and vertical scrollbars work: ' + $previewScrollViewer.BoundingRectangle + [Environment]::NewLine))

        # Keep the preview open but move it below the editor caption. The hosted
        # desktop is narrower than both windows side-by-side, so a top-left
        # preview can otherwise occlude the editor's native title bar.
        $previewBoundsBeforeEditorCaption = $editorPreview.BoundingRectangle
        $desktopBounds = $automation.GetDesktop().BoundingRectangle
        $previewHandleBeforeEditorCaption = [IntPtr]([int]$editorPreview.Properties.NativeWindowHandle.Value)
        if ($previewHandleBeforeEditorCaption -eq [IntPtr]::Zero) {
            throw 'Image preview did not expose a native window handle before editor caption drag.'
        }
        $previewBottomY = [int]($desktopBounds.Bottom - $previewBoundsBeforeEditorCaption.Height - 8)
        if (-not [QnBotNative.LibrarySearch]::SetWindowPos(
            $previewHandleBeforeEditorCaption, [IntPtr]::Zero,
            [int]($desktopBounds.Left + 8), $previewBottomY,
            [int]$previewBoundsBeforeEditorCaption.Width,
            [int]$previewBoundsBeforeEditorCaption.Height, $resizeFlags)) {
            throw ('Unable to move preview below editor caption for independent drag acceptance. Win32Error=' + [Runtime.InteropServices.Marshal]::GetLastWin32Error())
        }
        Start-Sleep -Milliseconds 300
        $editorPreview = Wait-OwnedWindowById $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 10
        $previewBoundsBeforeEditorCaption = $editorPreview.BoundingRectangle
        [IO.File]::AppendAllText($LogPath, ('Preview moved below editor title bar while both windows remain open: ' + $previewBoundsBeforeEditorCaption + [Environment]::NewLine))

        # Move the preview through its native caption, then independently move
        # the editor through its own caption while the preview remains open.
        $beforePreviewDragBounds = $editorPreview.BoundingRectangle
        $previewDeltaX = 0
        $previewDeltaY = 0
        if (($beforePreviewDragBounds.Right + 72) -lt ($desktopBounds.Right - 8)) {
            $previewDeltaX = 72
        } elseif (($beforePreviewDragBounds.Left - 72) -gt ($desktopBounds.Left + 8)) {
            $previewDeltaX = -72
        } elseif (($beforePreviewDragBounds.Bottom + 48) -lt ($desktopBounds.Bottom - 8)) {
            $previewDeltaY = 48
        } else {
            $previewDeltaY = -48
        }
        Move-WindowByCaption $editorPreview $previewDeltaX $previewDeltaY 'image preview'
        $editorPreview = Wait-OwnedWindowById $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 10
        $afterPreviewDragBounds = $editorPreview.BoundingRectangle
        if ([Math]::Abs($afterPreviewDragBounds.X - $beforePreviewDragBounds.X) -lt 10 -and
            [Math]::Abs($afterPreviewDragBounds.Y - $beforePreviewDragBounds.Y) -lt 10) {
            throw ('Dragging the native preview title bar did not move the preview window. Before=[' + $beforePreviewDragBounds + ']; after=[' + $afterPreviewDragBounds + ']')
        }
        if ($editorPreview.IsOffscreen) { throw 'Dragged image preview window became offscreen.' }
        [IO.File]::AppendAllText($LogPath, ('Image preview native title bar moved window: before=' + $beforePreviewDragBounds + '; after=' + $afterPreviewDragBounds + [Environment]::NewLine))

        $beforeEditorDragBounds = $imageEditor.BoundingRectangle
        $editorDeltaX = if (($beforeEditorDragBounds.Right + 48) -lt ($desktopBounds.Right - 8)) { 48 } else { -48 }
        Move-WindowByCaption $imageEditor $editorDeltaX 20 'image knowledge editor'
        $imageEditor = Wait-OwnedWindowById $app $automation $window $imageEditorId 10
        $afterEditorDragBounds = $imageEditor.BoundingRectangle
        if ([Math]::Abs($afterEditorDragBounds.X - $beforeEditorDragBounds.X) -lt 10 -and
            [Math]::Abs($afterEditorDragBounds.Y - $beforeEditorDragBounds.Y) -lt 10) {
            throw ('Dragging the native editor title bar did not move the editor window. Before=[' + $beforeEditorDragBounds + ']; after=[' + $afterEditorDragBounds + ']')
        }
        $editorPreview = Wait-OwnedWindowById $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 10
        $previewAfterEditorDragBounds = $editorPreview.BoundingRectangle
        if ([Math]::Abs($previewAfterEditorDragBounds.X - $afterPreviewDragBounds.X) -gt 10 -or
            [Math]::Abs($previewAfterEditorDragBounds.Y - $afterPreviewDragBounds.Y) -gt 10) {
            throw ('Moving the editor unexpectedly moved the independently controlled preview window. Preview before=[' + $afterPreviewDragBounds + ']; after editor drag=[' + $previewAfterEditorDragBounds + ']')
        }
        [IO.File]::AppendAllText($LogPath, ('Image editor native title bar moved independently while preview remained open: before=' + $beforeEditorDragBounds + '; after=' + $afterEditorDragBounds + [Environment]::NewLine))

        $imageDescription = Wait-ElementById $imageEditor 'KnowledgeV2.ImageKnowledge.Description'
        Set-Value $imageDescription '预览打开时仍可编辑和保存'
        $saveButtonWhilePreviewOpen = Wait-Enabled (Wait-ElementById $imageEditor 'KnowledgeV2.ImageKnowledge.Save')
        $saveBounds = $saveButtonWhilePreviewOpen.BoundingRectangle
        $previewBounds = $editorPreview.BoundingRectangle
        $overlapWidth = [Math]::Max(0, [Math]::Min($saveBounds.Right, $previewBounds.Right) - [Math]::Max($saveBounds.Left, $previewBounds.Left))
        $overlapHeight = [Math]::Max(0, [Math]::Min($saveBounds.Bottom, $previewBounds.Bottom) - [Math]::Max($saveBounds.Top, $previewBounds.Top))
        if ($overlapWidth -gt 0 -and $overlapHeight -gt 0) {
            throw 'Modeless image preview overlaps the editor Save button; the user cannot save without moving the preview.'
        }
        if ($saveButtonWhilePreviewOpen.IsOffscreen) {
            throw 'Editor Save button is not visible while the original image preview is open.'
        }
        [IO.File]::AppendAllText($LogPath, ('Editor Save button remains visible beside preview: ' + $saveBounds + [Environment]::NewLine))
        Set-Value $imageDescription '预览打开时仍可编辑和保存'
        $saveButtonWhilePreviewOpen.Click()
        Wait-EditorClosed $app $automation $window -id $imageEditorId

        $imageEditButton = Wait-Enabled (Wait-ElementById $imageGrid 'KnowledgeV2.ImageKnowledge.Edit')
        $imageEditor = Activate-EditorButton $imageEditButton $app $automation $window 'verify saved image knowledge edit' $imageEditorId
        $persistedHitInfo = Get-Value (Wait-ElementById $imageEditor 'KnowledgeV2.ImageKnowledge.HitInfo')
        $persistedDescription = Get-Value (Wait-ElementById $imageEditor 'KnowledgeV2.ImageKnowledge.Description')
        if ($persistedHitInfo -ne $expectedHitInfo -or $persistedDescription -ne '预览打开时仍可编辑和保存') {
            throw ('Image knowledge edit was not persisted while preview was open. HitInfo=[' + $persistedHitInfo + ']; Description=[' + $persistedDescription + ']')
        }
        $imageEditorWindow = [FlaUI.Core.AutomationElements.Window]::new($imageEditor.FrameworkAutomationElement)
        $imageEditorWindow.Close()
        Wait-EditorClosed $app $automation $window -id $imageEditorId

        # Keep the original list preview alive throughout the entire edit,
        # scrolling and independent drag sequence; close it only after save
        # persistence has been verified so the child run leaves no UI behind.
        $previewWindowToClose = Wait-OwnedWindowById $app $automation $window 'KnowledgeV2.ImageKnowledge.PreviewWindow' 10
        $previewWindowWrapper = [FlaUI.Core.AutomationElements.Window]::new($previewWindowToClose.FrameworkAutomationElement)
        $previewWindowWrapper.Close()
        Start-Sleep -Milliseconds 180
        [IO.File]::AppendAllText($LogPath, ('Original list preview closed after save verification: ' + $originalListPreviewHandle + [Environment]::NewLine))

    }
    catch {
        if (-not [string]::IsNullOrWhiteSpace($LogPath)) {
            [IO.File]::AppendAllText($LogPath, ('FAIL: ' + $_.Exception.ToString() + [Environment]::NewLine))
        }
        throw
    }
    finally {
        if ($null -ne $automation) { $automation.Dispose() }
    }
    # Publish success only after all UI assertions and automation cleanup finish.
    [IO.File]::WriteAllText($LogPath, 'PASS: WPF navigation, create, search, edit cancel/save, persisted values, modeless image preview, native caption drag for editor and preview, editor and preview scrollbars, edit while preview is open, and line-preserving hit-info auto-organize.')
    [IO.File]::WriteAllText(($LogPath + '.result.tmp'), 'passed')
    [IO.File]::Move(($LogPath + '.result.tmp'), ($LogPath + '.result'))
    exit 0
}

$tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('qnbot-knowledge-ui-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null
$shopKey = 'qn_' + [Guid]::NewGuid().ToString('N').Substring(0,12).ToLowerInvariant()
$seller = 'ui-acceptance-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$title = 'UI验收知识-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$originalAnswer = 'UI自动化验收标准答案-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$updatedAnswer = 'UI自动化保存后的答案-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$logPath = Join-Path $tempRoot 'ui-acceptance.log'
$registryPath = ''
$registryExisted = $false
$registryBackup = $null
$defaultShopRoot = ''
$uiProcess = $null
$timer = $null
$completion = @{ TimedOut = $false }
try {
    $bot = [Reflection.Assembly]::LoadFrom($BotAssembly)
    $providerType = $bot.GetType('Bot.ShopScope.ShopScopedPathProvider',$true)
    $provider = [Activator]::CreateInstance($providerType)
    $registryPath = [string]$provider.RegistryPath
    $registryExisted = [IO.File]::Exists($registryPath)
    if ($registryExisted) { $registryBackup = [IO.File]::ReadAllBytes($registryPath) }

    $locatorType = $bot.GetType('Bot.ShopScope.ShopContextLocator',$true)
    $profilesField = $locatorType.GetField('Profiles',[Reflection.BindingFlags]'Public,NonPublic,Static')
    $profiles = $profilesField.GetValue($null)
    $profileStoreType = $bot.GetType('Bot.ShopScope.ShopProfileStore',$true)
    $shopType = $bot.GetType('Bot.ShopScope.ShopContext',$true)
    $shopCtor = $shopType.GetConstructor(
        [Reflection.BindingFlags]'Instance,Public,NonPublic',
        $null,[type[]]@([string],[string],[string],[string],[bool],[string]),$null)
    $shop = $shopCtor.Invoke([object[]]@($shopKey,'qianniu','ui-acceptance-stable-id',$seller,$true,$seller))
    $null = $profileStoreType.GetMethod('GetOrCreate').Invoke($profiles,[object[]]@($shop))
    $defaultShopRoot = [string]$provider.GetShopRoot($shop)

    Add-Type -AssemblyName PresentationFramework
    $application = New-Object System.Windows.Application
    $application.ShutdownMode = [System.Windows.ShutdownMode]::OnMainWindowClose
    $application.add_DispatcherUnhandledException({
        param($sender, $eventArgs)
        try {
            [IO.File]::AppendAllText($logPath, ("WPF dispatcher exception: " + $eventArgs.Exception.ToString() + [Environment]::NewLine))
        } catch { }
        $eventArgs.Handled = $true
    })

    # Seed one real shop-scoped image with valid PNG bytes. The page's Loaded
    # callback runs only when Application.Run starts, so it will read this row.
    # Use a CLR string directly: Join-Path can wrap its output as a PSObject,
# which MethodInfo.Invoke cannot bind to the Save overload's string parameter.
$previewImagePath = [IO.Path]::Combine($tempRoot, 'ui-image-preview.png')
    $previewBitmap = [System.Windows.Media.Imaging.WriteableBitmap]::new(
        1600,1200,96,96,[System.Windows.Media.PixelFormats]::Bgr32,$null)
    $previewPixels = [byte[]]::new(1600 * 1200 * 4)
    $previewBitmap.WritePixels([System.Windows.Int32Rect]::new(0,0,1600,1200),$previewPixels,1600 * 4,0)
    $previewEncoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $previewEncoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($previewBitmap))
    $previewStream = [IO.File]::Open($previewImagePath,[IO.FileMode]::Create)
    try { $previewEncoder.Save($previewStream) } finally { $previewStream.Dispose() }

    $imageEntryType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeEntry',$true)
    $imageEntry = [Activator]::CreateInstance($imageEntryType)
    $imageEntry.EntityId = 'ui-image-preview-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
    $imageEntry.ImageName = 'ui-image-preview.png'
    $imageEntry.OcrText = 'UI验收原图 OCR 内容'
    $imageEntry.HitInfo = 'UI验收原图'
    $imageEntry.Description = '用于验证图片知识原图预览'
    $imageEntry.Enabled = $true
    $imageServiceType = $bot.GetType('Bot.ChromeNs.VisualImageKnowledgeService',$true)
    $saveImageMethod = $imageServiceType.GetMethod(
        'Save',[Reflection.BindingFlags]'Public,Static',$null,
        [type[]]@([string],[string],$imageEntryType,[string]),$null)
    if ($null -eq $saveImageMethod) { throw 'Public image knowledge Save overload was not found.' }
    $shopSettingsScopeType = $bot.GetType('Bot.ShopScope.ShopSettingsScope',$true)
    $enterShopScope = $shopSettingsScopeType.GetMethod('Enter',[type[]]@($shopType,[bool]))
    if ($null -eq $enterShopScope) { throw 'ShopSettingsScope.Enter overload was not found for image preview fixture.' }
    $shopSettingsScope = $enterShopScope.Invoke($null,[object[]]@($shop,$false))
    try {
        # DbHelper is process-static. Initialize it while the fixture shop scope is
        # active so the test database and image bytes are removed with this shop root.
        $savedImage = $saveImageMethod.Invoke($null,[object[]]@($shopKey,$seller,$imageEntry,$previewImagePath))
    } finally {
        if ($null -ne $shopSettingsScope) { $shopSettingsScope.Dispose() }
    }
    if ($null -eq $savedImage -or -not [IO.File]::Exists([string]$savedImage.ImagePath)) {
        throw 'The UI preview fixture did not persist its managed original image.'
    }

    $windowType = $bot.GetType('Bot.Knowledge.KnowledgeCenterWindow',$true)
    $show = $windowType.GetMethod('ShowForSeller',[Reflection.BindingFlags]'Public,NonPublic,Static')
    $window = $show.Invoke($null,[object[]]@($null,$seller,$shopKey))
    $application.MainWindow = $window


    $scriptPath = (Resolve-Path -LiteralPath $MyInvocation.MyCommand.Path).Path
    function Quote-ProcessArgument([string]$value) {
        return ([string][char]34 + $value + [string][char]34)
    }
    $arguments = @(
        '-NoProfile','-NonInteractive','-ExecutionPolicy Bypass',
        ('-File ' + (Quote-ProcessArgument $scriptPath)),
        '-Mode child',
        ('-TargetPid ' + $PID),
        ('-ShopKey ' + (Quote-ProcessArgument $shopKey)),
        ('-Seller ' + (Quote-ProcessArgument $seller)),
        ('-Title ' + (Quote-ProcessArgument $title)),
        ('-OriginalAnswer ' + (Quote-ProcessArgument $originalAnswer)),
        ('-UpdatedAnswer ' + (Quote-ProcessArgument $updatedAnswer)),
        ('-BotAssembly ' + (Quote-ProcessArgument $BotAssembly)),
        ('-LogPath ' + (Quote-ProcessArgument $logPath))
    ) -join ' '
    $uiProcess = Start-Process -FilePath 'powershell.exe' -ArgumentList $arguments -PassThru -NoNewWindow

    $deadline = [DateTime]::UtcNow.AddMinutes(4)
    $timer = New-Object System.Windows.Threading.DispatcherTimer
    $timer.Interval = [TimeSpan]::FromMilliseconds(250)
    $timer.Add_Tick({
        if ($uiProcess.HasExited) {
            $timer.Stop()
            $application.Shutdown()
        } elseif ([DateTime]::UtcNow -gt $deadline) {
            $completion.TimedOut = $true
            try { Stop-Process -Id $uiProcess.Id -Force } catch { }
            $timer.Stop()
            $application.Shutdown()
        }
    })
    $timer.Start()
    $null = $application.Run()
    $uiProcess.WaitForExit()
    if ($completion.TimedOut) { throw 'Windows knowledge center UI acceptance timed out after four minutes.' }
    $exitCode = $uiProcess.ExitCode
    $statusPath = $logPath + '.result'
    $passed = [IO.File]::Exists($statusPath) -and [IO.File]::ReadAllText($statusPath) -ceq 'passed'
    # Windows PowerShell can leave ExitCode unavailable for Start-Process.
    # The child must supply its fresh completion marker even when the code is zero.
    if (!$passed -or ($null -ne $exitCode -and $exitCode -ne 0)) {
        $exitDetail = if ($null -eq $exitCode) { 'unavailable' } else { [string]$exitCode }
        $details = if ([IO.File]::Exists($logPath)) { [IO.File]::ReadAllText($logPath) } else { 'No UI acceptance log was produced.' }
        throw ('Windows knowledge center UI acceptance failed (exitCode=' + $exitDetail + '): ' + $details)
    }
    Write-Host ([IO.File]::ReadAllText($logPath))
}
finally {
    if ($null -ne $timer) { try { $timer.Stop() } catch { } }
    if ($null -ne $uiProcess -and -not $uiProcess.HasExited) {
        try { Stop-Process -Id $uiProcess.Id -Force } catch { }
    }
    if (-not [string]::IsNullOrWhiteSpace($registryPath)) {
        try {
            if ($registryExisted) { [IO.File]::WriteAllBytes($registryPath,$registryBackup) }
            else { Remove-Item -LiteralPath $registryPath -Force -ErrorAction SilentlyContinue }
        } catch { }
    }
    if (-not [string]::IsNullOrWhiteSpace($defaultShopRoot)) {
        Remove-Item -LiteralPath $defaultShopRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}
