param([Parameter(Mandatory)][string]$OpenCode)

$ErrorActionPreference = 'Stop'
$OpenCode = (Resolve-Path -LiteralPath $OpenCode).Path
$repo = Split-Path -Parent $PSScriptRoot
$root = Join-Path $repo ('outputs/opencode-v2-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$work = Join-Path $root 'workspace'
$config = Join-Path $root 'config/opencode'
$plugins = Join-Path $config 'plugins'
New-Item -Path $plugins, $work -ItemType Directory -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repo 'src/shared/integrations/opencode/agent-halo-status.js') -Destination $plugins

$values = @{
    HOME = $root; USERPROFILE = $root; XDG_CONFIG_HOME = (Join-Path $root 'config')
    XDG_DATA_HOME = (Join-Path $root 'data'); XDG_STATE_HOME = (Join-Path $root 'state')
    XDG_CACHE_HOME = (Join-Path $root 'cache'); OPENCODE_PASSWORD = [guid]::NewGuid().ToString('N')
    OPENCODE_CONFIG_DIR = $null; OPENCODE_CONFIG = $null; OPENCODE_CONFIG_CONTENT = $null
}
$original = @{}
foreach ($entry in $values.GetEnumerator()) {
    $original[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key)
    [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
}
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$server = $null
try {
    $secret = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("opencode:$($values.OPENCODE_PASSWORD)"))
    $headers = @{ Authorization = "Basic $secret" }
    $base = "http://127.0.0.1:$port"
    $scope = '?location%5Bdirectory%5D=' + [Uri]::EscapeDataString($work)
    $server = Start-Process -FilePath $OpenCode -ArgumentList @('serve', '--hostname', '127.0.0.1', '--port', "$port", '--log-level', 'debug') `
        -WorkingDirectory $work -WindowStyle Hidden -PassThru ` -RedirectStandardOutput (Join-Path $root 'stdout.log') -RedirectStandardError (Join-Path $root 'stderr.log')
    $session = $null
    for ($i = 0; $i -lt 40; $i++) {
        if ($server.HasExited) { throw "OpenCode exited with $($server.ExitCode)" }
        try {
            $null = Invoke-RestMethod "$base/api/plugin$scope" -Headers $headers -TimeoutSec 4
            $session = Invoke-RestMethod "$base/api/session$scope" -Headers $headers -Method Post -ContentType 'application/json' `
                -Body '{"title":"Agent Halo compatibility test"}' -TimeoutSec 1
            break
        } catch {
            if ($_.Exception.Response) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
    if ($session.data) { $session = $session.data }
    if (!$session.id) { throw "No test session. Debug logs: $root" }
    $snapshots = Join-Path $root '.agent-halo/cache/opencode'
    function Wait-SessionState($state) {
        for ($i = 0; $i -lt 30; $i++) {
            $rows = Get-ChildItem $snapshots -Filter "$($server.Id)-*.json" -ErrorAction SilentlyContinue | ForEach-Object {
                try { (Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json).sessions } catch {}
            }
            if ($rows | Where-Object { $_.id -eq $session.id -and $_.state -eq $state }) { return }
            Start-Sleep -Milliseconds 250
        }
        throw "Session did not reach $state. Debug logs: $root"
    }
    Wait-SessionState 'idle'
    $form = Invoke-RestMethod "$base/api/session/$($session.id)/form$scope" -Headers $headers -Method Post -ContentType 'application/json' `
        -Body '{"title":"Status check","fields":[{"key":"value","type":"string","required":true}]}' -TimeoutSec 4
    if ($form.data) { $form = $form.data }
    Wait-SessionState 'attention'
    $null = Invoke-RestMethod "$base/api/session/$($session.id)/form/$($form.id)/reply$scope" -Headers $headers -Method Post -ContentType 'application/json' `
        -Body '{"answer":{"value":"ok"}}' -TimeoutSec 4
    Wait-SessionState 'idle'
    Write-Output 'PASS: OpenCode V2 plugin load, session creation, form attention, and return to idle.'
} finally {
    if ($server -and !$server.HasExited) { Stop-Process -InputObject $server; $server.WaitForExit(5000) | Out-Null }
    foreach ($entry in $original.GetEnumerator()) { [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value) }
}
