[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$originalLocation = Get-Location
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('referencerag-deploy-test-' + [guid]::NewGuid().ToString('N'))
$fixtureScripts = Join-Path $fixture 'scripts'
$fixtureEnv = Join-Path $fixture 'env'
$deployScript = Join-Path $fixtureScripts 'deploy-linux.ps1'
$devConfig = Join-Path $fixtureEnv '.envdev'
$prodConfig = Join-Path $fixtureEnv '.envprod'
$frontendDir = 'Business/ReferenceRAG.Business/wwwroot'
$fixtureState = @{ RemoteStatus = 0; Payload = ''; Files = @(); RuntimeEnv = '' }
$sshCalls = [System.Collections.Generic.List[string]]::new()
$failures = [System.Collections.Generic.List[string]]::new()

# These commands take precedence over executables in the copied script's scope.
# The SSH stub rejects any command outside the deployment paths under test.
function ssh {
    $command = $args[-1]
    $sshCalls.Add($command)
    $global:LASTEXITCODE = 0
    switch -Wildcard ($command) {
        'mkdir -p *' { return }
        'test -s *' { return 'EXISTS' }
        'remoteScript=*' {
            if ($command -notmatch 'printf %s ([A-Za-z0-9+/=]+) \| base64') { throw 'Missing deployment script payload' }
            $fixtureState.Payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Matches[1]))
            $global:LASTEXITCODE = $fixtureState.RemoteStatus
            if ($fixtureState.RemoteStatus -eq 0) { return 'Production container is healthy.' }
            return
        }
        'uptime' { return 'fixture uptime' }
        'docker --version *' { return 'fixture Docker' }
        'if command -v nvidia-smi*' { return 'fixture hardware' }
        'docker ps -a *' { return '' }
        'exec 9>*' { return 'fixture Dev container' }
        'docker inspect *State.Status*' { return 'running' }
        'docker inspect *State.Health.Status*' { return 'starting' }
        'curl *' { return '503' }
        'rm -f -- *' { return }
        default { throw "Unexpected SSH command in test: $command" }
    }
}

function icacls.exe {}
function Start-Sleep { param([int]$Seconds) }
function git {
    if ($args -contains 'archive') {
        $archiveOption = $args | Where-Object { $_ -like '--output=*' } | Select-Object -First 1
        Set-Content -LiteralPath $archiveOption.Substring(9) -Value 'fixture archive'
        $global:LASTEXITCODE = 0
        return
    }
    if ($args -notcontains 'ls-files') { throw 'Unexpected Git call in deployment test' }
    $global:LASTEXITCODE = 0
    return "$frontendDir/index.html", "$frontendDir/app.js", "$frontendDir/tests/dev.test.js", "$frontendDir/.env"
}

function Start-Process {
    param($FilePath, $ArgumentList, $RedirectStandardInput, [switch]$NoNewWindow, [switch]$Wait, [switch]$PassThru)
    $command = $ArgumentList[-1]
    if ($FilePath -eq 'ssh' -and $command -like 'umask 077*') {
        $sshCalls.Add($command)
        $fixtureState.RuntimeEnv = [IO.File]::ReadAllText($RedirectStandardInput)
        return [pscustomobject]@{ ExitCode = 0 }
    }
    if ($FilePath -eq 'ssh' -and $command -like 'flock -n *tar -xzf*') {
        $sshCalls.Add($command)
        return [pscustomobject]@{ ExitCode = 0 }
    }
    if ($FilePath -ne 'ssh' -or $command -notlike 'remoteScript=*') { throw 'Unexpected process launch during deployment test' }
    $sshCalls.Add($command)
    $fixtureState.Files = @(& tar.exe -tzf $RedirectStandardInput)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot list the frontend test archive' }
    return [pscustomobject]@{ ExitCode = $fixtureState.RemoteStatus }
}

function Test-Deployment {
    param(
        [string]$Name,
        [hashtable]$Options,
        [string]$ExpectedError,
        [string]$ExpectedSuccess = 'Completed Successfully',
        [string]$ExpectedProbe = 'base64 -d',
        [switch]$ExpectNoSsh
    )

    $sshCalls.Clear()
    $caughtError = $null
    $output = [System.Collections.Generic.List[string]]::new()
    try {
        & $deployScript @Options *>&1 | ForEach-Object { $output.Add([string]$_) }
    }
    catch {
        $caughtError = $_.Exception.Message
    }
    finally {
        Set-Location $originalLocation
    }

    if ($ExpectedError) {
        if ($caughtError -notmatch $ExpectedError) {
            $failures.Add("${Name}: expected '$ExpectedError', got '$caughtError'")
        }
        if ($output -match 'Completed Successfully') {
            $failures.Add("${Name}: failed deployment reported success")
        }
    }
    elseif ($caughtError -or -not ($output -match $ExpectedSuccess)) {
        $failures.Add("${Name}: expected deployment success, got '$caughtError'")
    }

    if ($ExpectNoSsh -and $sshCalls.Count -ne 0) {
        $failures.Add("${Name}: reached SSH before validating arguments")
    }
    if (-not $ExpectNoSsh -and -not ($sshCalls -match $ExpectedProbe)) {
        $failures.Add("${Name}: did not make expected probe '$ExpectedProbe'")
    }
}

try {
    New-Item -ItemType Directory -Path $fixtureScripts, $fixtureEnv | Out-Null
    foreach ($file in @('deploy-linux.ps1', 'deploy-official.sh', 'deploy-frontend.sh')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $fixtureScripts
    }
    Set-Content -LiteralPath $devConfig -Value 'DEPLOY_SSH_KEY=mock-key-fixture'
    Set-Content -LiteralPath (Join-Path $fixtureEnv '.envdev.template') -Value '# dev fixture'

    $image = 'registry.example.com/referencerag@sha256:' + ('a' * 64)
    Test-Deployment 'Official config missing' @{Mode = 'Official'; Image = $image} 'Official deployment config .+ not found' -ExpectNoSsh
    if (Test-Path -LiteralPath $prodConfig) { throw 'Missing Official configuration was created' }

    Set-Content -LiteralPath $prodConfig -Value 'DEPLOY_SSH_KEY=mock-key-fixture'
    Test-Deployment 'Explicit Official config missing' @{Mode = 'Official'; EnvFile = 'env/missing'; Image = $image} 'Official deployment config .+ not found' -ExpectNoSsh
    if (Test-Path -LiteralPath (Join-Path $fixtureEnv 'missing')) { throw 'Missing explicit configuration was created' }
    Test-Deployment 'Dev file supplied to Official' @{Mode = 'Official'; EnvFile = 'env/../env/.envdev'; Image = $image} 'requires a production config' -ExpectNoSsh
    Test-Deployment 'Official health check cannot be disabled' @{Mode = 'Official'; Image = $image; NoHealthCheck = $true} 'requires a health check' -ExpectNoSsh
    Test-Deployment 'Official requires explicit host' @{Mode = 'Official'; Image = $image} 'requires an explicit valid DEPLOY_HOST' -ExpectNoSsh

    Add-Content -LiteralPath $prodConfig -Value @('DEPLOY_HOST=server.example.com', "DOCKER_IMAGE=$image", 'HARDWARE_ACCELERATION=rocm')
    Test-Deployment 'Official refuses mutable image override' @{Mode = 'Official'; Image = 'registry.example.com/referencerag:latest'} 'requires a registry image digest' -ExpectNoSsh
    $fixtureState.RemoteStatus = 44
    Test-Deployment 'Official remote health or recovery failure' @{Mode = 'Official'; Image = $image} 'Official deployment failed \(SSH exit code 44\)'

    $fixtureState.RemoteStatus = 0
    Test-Deployment 'Official digest from production config' @{Mode = 'Official'}
    if (-not $fixtureState.Payload.StartsWith("set -- 'referencerag' '5123' 'rocm' '$image' ")) { throw 'Incorrect Official image or hardware argument' }
    $localId = 'sha256:' + ('b' * 64)
    Test-Deployment 'Official explicit local image ID' @{Mode = 'Official'; EnvFile = $prodConfig; Image = $localId}
    if (-not $fixtureState.Payload.StartsWith("set -- 'referencerag' '5123' 'rocm' '$localId' ")) { throw 'Incorrect local image override' }
    $fixtureMaster = 'mock-master-fixture'
    Add-Content -LiteralPath $prodConfig -Value "REFERENCERAG_MASTER_KEY=$fixtureMaster"
    Test-Deployment 'Official master key travels through runtime environment stream' @{Mode = 'Official'}
    if ($fixtureState.Payload.Contains($fixtureMaster) -or ($sshCalls -match $fixtureMaster) -or
        -not $fixtureState.RuntimeEnv.Contains("MasterKey=$fixtureMaster")) { throw 'Official master key was not passed through the isolated environment stream' }
    Test-Deployment 'Dev default configuration' @{CheckOnly = $true; NoHealthCheck = $true} `
        -ExpectedSuccess 'Mode=Dev,.+Container=referencerag-dev' -ExpectedProbe '^docker --version'
    Test-Deployment 'Dev full deployment health failure' @{SyncMethod = 'GitArchive'; SkipBuild = $true} `
        'Dev container did not reach healthy status' -ExpectedProbe 'docker inspect'
    Add-Content -LiteralPath $devConfig -Value 'TEST_DATASET_TIER=Smoke'
    New-Item -ItemType Directory -Path (Join-Path $fixtureEnv 'data-prepared/smoke') | Out-Null
    Test-Deployment 'Dev explicit None skips configured Smoke dataset' `
        @{SyncMethod = 'GitArchive'; SkipBuild = $true; NoHealthCheck = $true; SyncDataset = 'None'} -ExpectedProbe '^exec 9>'
    if ($sshCalls -match 'mkdir -p .+/sources/smoke$') { throw 'Dev deployment attempted to write the configured dataset' }

    $fixtureFrontend = Join-Path $fixture $frontendDir
    New-Item -ItemType Directory -Path (Join-Path $fixtureFrontend 'tests') | Out-Null
    foreach ($file in @('index.html', 'app.js', 'tests/dev.test.js', '.env')) {
        Set-Content -LiteralPath (Join-Path $fixtureFrontend $file) -Value 'fixture asset'
    }
    Test-Deployment 'Dev frontend transfer' @{FrontendOnly = $true} -ExpectedSuccess 'Frontend hot-sync verified'
    if ((($fixtureState.Files | Sort-Object) -join ',') -ne './app.js,./index.html') { throw 'Frontend archive included unexpected paths' }
    $fixtureState.RemoteStatus = 42
    Test-Deployment 'Official frontend transfer failure' @{Mode = 'Official'; FrontendOnly = $true} 'Frontend sync or HTTP verification failed'

    if ($failures.Count) {
        throw ($failures -join [Environment]::NewLine)
    }
    Write-Host 'PASS: 15 isolated deployment cases'
}
finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $fixturePath = [IO.Path]::GetFullPath($fixture)
    if ((Split-Path -Parent $fixturePath) -eq $tempRoot -and (Test-Path -LiteralPath $fixturePath -PathType Container)) {
        Remove-Item -LiteralPath $fixturePath -Recurse -Force
    }
}
