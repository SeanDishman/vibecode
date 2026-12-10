param([switch] $NoBuild, [ValidatePattern('^[a-zA-Z0-9-]*$')][string] $BuildSlot = '')
$ErrorActionPreference = 'Stop'
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$testEnvironment = @{}
$accountRoot = Join-Path $repositoryRoot ('artifacts\test-accounts-' + [Guid]::NewGuid().ToString('N'))
foreach ($name in @('VIBECODE_DATA_DIR','CODEX_HOME','VIBECODE_CODEX_ACCOUNT_STORE','VIBECODE_CODEX_LEGACY_HOME','VIBECODE_CLAUDE_ACCOUNT_STORE','CLAUDE_CONFIG_DIR','GEMINI_CLI_HOME')) {
    $testEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    $directory = Join-Path $accountRoot $name
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    [Environment]::SetEnvironmentVariable($name, $directory, 'Process')
}
Push-Location -LiteralPath $repositoryRoot
try {
    & (Join-Path $PSScriptRoot 'Test-PublicSource.ps1')
    $buildArguments = @()
    if ($BuildSlot) { $buildArguments = @("-p:OutputPath=bin-$BuildSlot/", "-p:BaseIntermediateOutputPath=obj-$BuildSlot/") }
    $builtProjects = [Collections.Generic.HashSet[string]]::new()
    function Invoke-Regression {
        param([string] $ProjectPath, [string[]] $ProjectArguments = @())
        $project = Join-Path $repositoryRoot "tests/$ProjectPath.csproj"
        if (-not $NoBuild -and $builtProjects.Add($ProjectPath)) {
            & dotnet build $project -c Release --nologo @buildArguments
            if ($LASTEXITCODE -ne 0) { throw "$ProjectPath build failed." }
        }
        $ErrorActionPreference = 'Continue'  # Windows PowerShell otherwise truncates native stderr on failure.
        & dotnet run --project $project -c Release --no-build @buildArguments -- @ProjectArguments
        $result = $LASTEXITCODE
        $ErrorActionPreference = 'Stop'
        if ($result -ne 0) { throw "$ProjectPath failed (exit $result)." }
    }
    Invoke-Regression 'desktop/public-edition/PublicTests'
    Invoke-Regression 'chat/model-picker/ChatModelPickerTests'
    Invoke-Regression 'providers/cli-installation/CliInstallTests'
    Invoke-Regression 'providers/usage/UsageAccountingTests'
    Invoke-Regression 'agents/bridge-usage/BridgeUsageTests'
    Invoke-Regression 'agents/mcp-host/McpHostTests' @('--only=bridge', '--quick')
    Invoke-Regression 'agents/mcp-host/McpHostTests' @('--only=fallback')
    Invoke-Regression 'agents/mcp-host/McpHostTests' @('--only=shared')
    Invoke-Regression 'agents/mcp-host/McpHostTests' @('--only=readers')
    Invoke-Regression 'agents/mcp-host/McpHostTests' @('--only=ui')
    Invoke-Regression 'chat/scrolling/AutoScrollTests'
    Invoke-Regression 'chat/thinking-rows/ThinkingRowTests'
    Invoke-Regression 'phone/connectivity/PhoneConnectivityTests'
    Invoke-Regression 'phone/mirroring/PhoneMirrorTests'
    Invoke-Regression 'phone/security/PhoneSecurityTests'
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests'
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--agent-swarm-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--phone-team-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--cli-setup-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--removed-gemini-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--worker-controls-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--ultrafast-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--bridge-accounts-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--jarvis-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--jarvis-capabilities-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--jarvis-desktop-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--terminal-input-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--terminal-rendering-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--terminal-reuse-only')
    Invoke-Regression 'agents/bridge-terminal/BridgeTerminalTests' @('--terminal-windows-only')
    Invoke-Regression 'desktop/telemetry/TelemetryTests'
    Invoke-Regression 'chat/rewind/RewindTests'
    Invoke-Regression 'agents/orchestration/OrchestratorGroupTests' @('--groups')
    Invoke-Regression 'agents/orchestration/OrchestratorGroupTests' @('--review-settings')
    & (Join-Path $repositoryRoot 'tests\Test-MobileTemplate.ps1')
    Write-Output 'All public regression checks passed. No live model calls were made.'
}
finally {
    Pop-Location
    foreach ($name in $testEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $testEnvironment[$name], 'Process') }
}
