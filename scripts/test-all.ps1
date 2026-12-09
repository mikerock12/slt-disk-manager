[CmdletBinding()]
param([switch]$Integration)
$ErrorActionPreference='Stop'
$projectRoot=Split-Path -Parent $PSScriptRoot
Push-Location $projectRoot
try {
    $env:DOTNET_CLI_HOME=Join-Path $projectRoot '.tools/dotnet-home'
    $env:NUGET_PACKAGES=Join-Path $projectRoot '.tools/nuget'
    foreach($project in @('tests/SLT.Controller.Tests','tests/SLT.WindowsAgent.Tests','tests/SLT.AiBridge.Tests','src/desktop/tests/SLT.Desktop.SmokeTests','src/network-boot/tests/SLT.NetworkBoot.Tests')) {
        dotnet run --project $project
        if($LASTEXITCODE -ne 0) { throw "Falha: $project" }
    }
    $go=Get-Command go -ErrorAction SilentlyContinue
    $goPath=if($go){$go.Source}else{Join-Path $projectRoot '.tools/go/bin/go.exe'}
    Push-Location src/rescue-agent
    try { & $goPath test ./...; if($LASTEXITCODE -ne 0){throw 'Testes Go falharam.'} } finally {Pop-Location}
    # Service scripts of the installers, in the Windows PowerShell the setup really uses. Validation mode and synthetic folders only.
    & (Join-Path $env:WINDIR ('System32','WindowsPowerShell','v1.0','powershell.exe' -join [IO.Path]::DirectorySeparatorChar)) -NoProfile -ExecutionPolicy Bypass -File tests/integration/server-setup-tests.ps1
    if($LASTEXITCODE -ne 0){throw 'Scripts de serviço dos instaladores falharam.'}
    if($Integration) {
        & ./rescue/windows-pe/Test-WinPEKit.ps1 -AgentPath ./artifacts/slt-winpe-agent.exe
        python tests/integration/rescue-e2e.py
        if($LASTEXITCODE -ne 0){throw 'Integração Rescue falhou.'}
        & tests/integration/windows-agent-e2e.ps1
        dotnet run --project tests/SLT.Controller.Tests -- --diagnostics-http
        if($LASTEXITCODE -ne 0){throw 'Integração HTTP de diagnóstico/IA falhou.'}
        dotnet run --project tests/SLT.WindowsAgent.Tests --no-build -- --e2e-files
        if($LASTEXITCODE -ne 0){throw 'Integração de arquivos falhou.'}
        python tests/integration/media-import-e2e.py
        if($LASTEXITCODE -ne 0){throw 'Integração de catálogo de mídia falhou.'}
        python tests/integration/network-boot-admin-e2e.py
        if($LASTEXITCODE -ne 0){throw 'Integração administrativa Network Boot falhou.'}
    }
} finally {Pop-Location}
