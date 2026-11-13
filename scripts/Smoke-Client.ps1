param([string]$Executable)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$root = Split-Path $PSScriptRoot -Parent
$exe = if ($Executable) { [IO.Path]::GetFullPath($Executable) } else { Join-Path $root 'artifacts\sqlite-desktop\client\Journal.Client.exe' }
if (-not (Test-Path $exe)) { throw 'Publish the current SQLite client first (scripts/Publish.ps1).' }
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$previousDatabase = $env:ConnectionStrings__Database
$previousStorage = $env:Storage__Root
$run = Join-Path $root ('.local\test-runs\startup_' + [Guid]::NewGuid().ToString('N'))
$env:ConnectionStrings__Database = "Data Source=$run\journal.db"
$env:Storage__Root = Join-Path $run 'files'
$process = $null
try {
    $process = Start-Process $exe -WorkingDirectory (Split-Path $exe) -PassThru
    if (-not $process.WaitForInputIdle(20000)) { throw 'Client did not become idle.' }
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "Client exited before creating a window ($($process.ExitCode))." }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($process.MainWindowHandle -eq [IntPtr]::Zero) { throw 'Published client did not create a window.' }
    $window = [System.Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
    $journalCondition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'DocumentsGrid')
    if (-not $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $journalCondition)) { throw "Journal did not open directly: $($window.Current.Name)" }
    $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object { $_.OwningProcess -eq $process.Id })
    if ($listeners.Count) { throw 'Desktop application opened a listening TCP port.' }
    $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($process.Id)" -ErrorAction Stop)
    if ($children.Count) { throw 'Desktop application spawned a child process at startup.' }
    Write-Output "WPF startup OK: $($window.Current.Name); one process, no listening TCP ports."
    $pattern = $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
    $pattern.Close()
    if (-not $process.WaitForExit(10000)) { throw 'Client did not exit after closing the journal.' }
    if ($process.ExitCode -ne 0) { throw "Client exit code: $($process.ExitCode)" }
    Write-Output 'Published client exited cleanly (0).'
} finally {
    if ($process) {
        if (-not $process.HasExited) { $process.CloseMainWindow() | Out-Null }
        $process.Dispose()
    }
    $env:ConnectionStrings__Database = $previousDatabase
    $env:Storage__Root = $previousStorage
}
