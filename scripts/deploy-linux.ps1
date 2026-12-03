<#
.SYNOPSIS
    ReferenceRAG Remote Linux Deployment & Inner-Loop Pipeline Script
.DESCRIPTION
    Implements a production-grade remote deployment workflow for Linux hosts using:
      - Strategy Pattern: Adaptive code sync (Auto / GitArchive / Direct / FrontendHotSync) & Hardware profiles (CPU, CUDA, Intel, ROCm)
      - Adapter Pattern: Windows OpenSSH execution adapter with ACL-restricted temporary key management
      - State Machine Pattern: Predictable deployment state transitions (Probe -> Sync -> Build -> Deploy -> HealthCheck)
.PARAMETER Mode
    Deployment mode: "Dev" (default, fast JIT build & live volume mount) or "Official" (GHCR prebuilt image pull).
.PARAMETER SyncMethod
    Sync strategy: "Auto" (clean tree -> GitArchive, dirty tree -> Direct), "Direct", or "GitArchive".
.PARAMETER FrontendOnly
    Syncs runtime frontend assets to the Dev bind mount or patches a running Official container for emergencies.
.PARAMETER Hardware
    Hardware acceleration strategy: "cpu", "cuda", "intel", or "rocm". Overrides .envdev setting if specified.
.PARAMETER EnvFile
    Environment configuration path. Defaults to "env/.envdev" for Dev and "env/.envprod" for Official.
    Official requires an existing production configuration file.
.PARAMETER CheckOnly
    Probes remote host connectivity, Docker engine, hardware capabilities, and exits.
.PARAMETER RemoteExec
    Executes an arbitrary shell command on the target host over the configured SSH tunnel.
.PARAMETER SkipBuild
    Skips the container image build step in Dev mode.
.PARAMETER NoHealthCheck
    Skips the post-deployment health check for Dev builds. Official rebuilds require the check.
.PARAMETER Image
    Official image override. Accepts a registry repository digest or an explicit local sha256 image ID.
.PARAMETER SyncDataset
    Dev dataset tier override. Pass None to suppress synchronization even if the profile specifies a tier.
#>

[CmdletBinding()]
param(
    [ValidateSet("Dev", "Official")]
    [string]$Mode = "Dev",

    [ValidateSet("Auto", "Direct", "GitArchive")]
    [string]$SyncMethod = "Auto",

    [switch]$FrontendOnly,

    [switch]$Force,

    [ValidateSet("", "cpu", "vulkan", "cuda", "intel", "rocm")]
    [string]$Hardware = "",

    [string]$EnvFile = "",

    [switch]$CheckOnly,

    [string]$RemoteExec = "",

    [switch]$SkipBuild,

    [switch]$SyncOnly,

    [switch]$NoHealthCheck,

    [string]$Image = "",

    [ValidateSet("None", "Smoke", "Core", "Full")]
    [string]$SyncDataset = "None"
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($EnvFile)) {
    $EnvFile = if ($Mode -eq "Official") { "env/.envprod" } else { "env/.envdev" }
}

$configPath = if ([IO.Path]::IsPathRooted($EnvFile)) { $EnvFile } else { Join-Path $RepoRoot $EnvFile }
$resolvedEnvPath = [IO.Path]::GetFullPath($configPath)
if ($Mode -eq "Official") {
    if ($resolvedEnvPath -eq (Join-Path $RepoRoot "env/.envdev")) {
        throw "Official requires a production config. Use env/.envprod or specify a production file with -EnvFile."
    }
    if (-not (Test-Path -LiteralPath $resolvedEnvPath -PathType Leaf)) {
        throw "Official deployment config '$EnvFile' not found. Create it from env/.envprod.template or specify an existing production file with -EnvFile."
    }
    if ($NoHealthCheck -and -not ($FrontendOnly -or $CheckOnly -or $RemoteExec)) {
        throw "Official requires a health check. Remove -NoHealthCheck to deploy."
    }
}

# --- 环境变量大小写重复兼容守卫 ---
# Windows 环境块中可能同时存在 HTTPS_PROXY 与 https_proxy（大小写不同、语义相同）。
# .NET 在构造子进程环境字典时按大小写不敏感比较，遇到重复键会抛异常，导致
# Start-Process（ssh 流式传输）直接崩溃。此处启动时合并重复项，脚本结束时恢复。
$RemovedDuplicateEnvValues = $null
try {
    $rawEnvLines = & cmd.exe /c set 2>$null
    $seenEnvNames = @{}
    $duplicateEnvGroups = @{}
    foreach ($line in $rawEnvLines) {
        $eqIndex = $line.IndexOf("=")
        if ($eqIndex -le 0) { continue }
        $envName = $line.Substring(0, $eqIndex)
        $envKey = $envName.ToLowerInvariant()
        if ($seenEnvNames.ContainsKey($envKey)) {
            if (-not $duplicateEnvGroups.ContainsKey($envKey)) {
                $duplicateEnvGroups[$envKey] = @($seenEnvNames[$envKey], $envName)
            }
            elseif ($duplicateEnvGroups[$envKey] -notcontains $envName) {
                $duplicateEnvGroups[$envKey] += $envName
            }
        }
        else {
            $seenEnvNames[$envKey] = $envName
        }
    }
    if ($duplicateEnvGroups.Count -gt 0) {
        $RemovedDuplicateEnvValues = @{}
        foreach ($envKey in $duplicateEnvGroups.Keys) {
            $envNames = $duplicateEnvGroups[$envKey]
            $primaryName = $envNames[0]
            $primaryValue = [System.Environment]::GetEnvironmentVariable($primaryName)
            foreach ($envName in $envNames) {
                [System.Environment]::SetEnvironmentVariable($envName, $null)
            }
            [System.Environment]::SetEnvironmentVariable($primaryName, $primaryValue)
            $RemovedDuplicateEnvValues[$primaryName] = $primaryValue
            Write-Host "[env] 已合并大小写重复环境变量: $($envNames -join ', ')" -ForegroundColor DarkYellow
        }
    }
}
catch {
    Write-Host "[env] 环境变量去重跳过: $($_.Exception.Message)" -ForegroundColor DarkYellow
}

# Helper display functions
function Write-Step([string]$msg) {
    Write-Host "`n====> $msg" -ForegroundColor Cyan
}

function Write-Success([string]$msg) {
    Write-Host " [OK] $msg" -ForegroundColor Green
}

function Write-Warn([string]$msg) {
    Write-Host " [!] $msg" -ForegroundColor Yellow
}

function Write-Fail([string]$msg) {
    Write-Host " [FAIL] $msg" -ForegroundColor Red
}

Set-Location $RepoRoot

# ------------------------------------------------------------------------------
# State 1: Configuration Loading & Parsing (Adapter Pattern)
# ------------------------------------------------------------------------------
Write-Step "State [INIT]: Resolving environment configuration from '$EnvFile'..."

if (-not (Test-Path -LiteralPath $resolvedEnvPath -PathType Leaf)) {
    $templatePath = Join-Path $RepoRoot "env/.envdev.template"
    if (Test-Path $templatePath) {
        Write-Warn "Configuration file '$EnvFile' not found. Creating from template '$templatePath'..."
        Copy-Item $templatePath $resolvedEnvPath -Force
        Write-Warn "Please edit '$EnvFile' with your target Linux host credentials and rerun."
        exit 1
    } else {
        throw "Deployment config '$EnvFile' not found, and template '$templatePath' is missing."
    }
}

# Parse env file (supporting multi-line private keys and comments)
$envMap = @{}
$lines = Get-Content -LiteralPath $resolvedEnvPath -Encoding UTF8
$currentKey = $null
$currentVal = ""
$inMultiLine = $false

foreach ($line in $lines) {
    $trimmed = $line.Trim()
    if (-not $inMultiLine) {
        if ($trimmed.StartsWith("#") -or [string]::IsNullOrWhiteSpace($trimmed)) {
            continue
        }
        if ($line -match '^([A-Za-z0-9_]+)=(.*)$') {
            $currentKey = $matches[1]
            $valPart = $matches[2]
            if ($valPart.StartsWith('"') -and -not ($valPart.EndsWith('"') -and $valPart.Length -gt 1)) {
                $inMultiLine = $true
                $currentVal = $valPart.Substring(1) + "`n"
            } else {
                $valClean = $valPart.Trim('"', "'")
                $envMap[$currentKey] = $valClean
                $currentKey = $null
            }
        }
    } else {
        if ($line.EndsWith('"')) {
            $currentVal += $line.Substring(0, $line.Length - 1)
            $envMap[$currentKey] = $currentVal
            $inMultiLine = $false
            $currentKey = $null
            $currentVal = ""
        } else {
            $currentVal += $line + "`n"
        }
    }
}

$deployHost = if ($envMap["DEPLOY_HOST"]) { $envMap["DEPLOY_HOST"] } else { "127.0.0.1" }
$deployPort = if ($envMap["DEPLOY_PORT"]) { [int]$envMap["DEPLOY_PORT"] } else { 22 }
$deployUser = if ($envMap["DEPLOY_USER"]) { $envMap["DEPLOY_USER"] } else { "root" }
$sshKeyContent = $envMap["DEPLOY_SSH_KEY"]
$containerBaseName = if ($envMap["DEPLOY_CONTAINER_NAME"]) { $envMap["DEPLOY_CONTAINER_NAME"] } else { "referencerag" }
$dockerImage = if ($Image) { $Image } else { $envMap["DOCKER_IMAGE"] }
$prodPort = if ($envMap["WEB_PORT"]) { [int]$envMap["WEB_PORT"] } else { 5123 }
$devPort = if ($envMap["DEV_WEB_PORT"]) { [int]$envMap["DEV_WEB_PORT"] } else { 5124 }
$remoteWorkdir = if ($envMap["DEPLOY_REMOTE_DIR"]) { $envMap["DEPLOY_REMOTE_DIR"] } else { "/opt/referencerag-dev" }
$remoteDataDir = if ($envMap["REMOTE_DATA_DIR"]) { $envMap["REMOTE_DATA_DIR"] } else { "referencerag-data" }
$remoteModelsDir = if ($envMap["REMOTE_MODELS_DIR"]) { $envMap["REMOTE_MODELS_DIR"] } else { "/opt/referencerag/models" }
$remoteSourcesDir = if ($envMap["REMOTE_SOURCES_DIR"]) { $envMap["REMOTE_SOURCES_DIR"] } else { "/opt/referencerag/sources" }
$masterKey = if ($envMap["REFERENCERAG_MASTER_KEY"]) { $envMap["REFERENCERAG_MASTER_KEY"] } else { "" }
$extraVolumes = if ($envMap["EXTRA_VOLUMES"]) { $envMap["EXTRA_VOLUMES"] } else { "" }
$extraDockerArgs = if ($envMap["EXTRA_DOCKER_ARGS"]) { $envMap["EXTRA_DOCKER_ARGS"] } else { "" }

# Hardware strategy resolution
$selectedHardware = if ($Hardware) { $Hardware.ToLower() } elseif ($envMap["HARDWARE_ACCELERATION"]) { $envMap["HARDWARE_ACCELERATION"].ToLower() } else { "cpu" }

# Version injection for container builds: `.git` is excluded from the Docker context, so
# Directory.Build.props' PopulateVersionFromGit cannot resolve a version inside the image.
# Compute the same triple the props would produce and pass it as build args.
function Resolve-BuildVersionTriple {
    $fallback = @{ Version = "1.0.0"; FileVersion = "1.0.0.0"; Informational = "1.0.0" }
    try {
        $desc = (& git describe --tags --always --match "v*" 2>$null | Select-Object -First 1)
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($desc)) { return $fallback }
        $desc = $desc.Trim()
        $baseMatch = [regex]::Match($desc, '^v?(\d+\.\d+\.\d+)')
        if (-not $baseMatch.Success) { return $fallback }
        $baseVersion = $baseMatch.Groups[1].Value
        $aheadMatch = [regex]::Match($desc, '^v?\d+\.\d+\.\d+-(\d+)')
        $commitsAhead = if ($aheadMatch.Success) { $aheadMatch.Groups[1].Value } else { "0" }
        $fileVersion = "$baseVersion.$commitsAhead"
        $version = if ($commitsAhead -eq "0") { $baseVersion } else { "$baseVersion-dev.$commitsAhead" }
        $informational = $desc -replace '^v', ''
        return @{ Version = $version; FileVersion = $fileVersion; Informational = $informational }
    }
    catch {
        return $fallback
    }
}
$buildVersion = Resolve-BuildVersionTriple
$versionBuildArgs = "--build-arg APP_VERSION='$($buildVersion.Version)' --build-arg APP_FILE_VERSION='$($buildVersion.FileVersion)' --build-arg APP_INFORMATIONAL_VERSION='$($buildVersion.Informational)'"
Write-Success "Build version injection: Version=$($buildVersion.Version), FileVersion=$($buildVersion.FileVersion), Informational=$($buildVersion.Informational)"

if ($Mode -eq "Official") {
    if ([string]::IsNullOrWhiteSpace($envMap["DEPLOY_HOST"]) -or $deployHost -notmatch '^[a-zA-Z0-9:][a-zA-Z0-9.:-]*$') {
        throw "Official requires an explicit valid DEPLOY_HOST in the production configuration."
    }
    if (-not ($FrontendOnly -or $CheckOnly -or $RemoteExec)) {
        $registryDigest = $dockerImage -cmatch '^[a-z0-9.-]+(?::[0-9]+)?(?:/[a-z0-9._-]+)+@sha256:[0-9a-f]{64}$'
        $explicitLocalId = $Image -cmatch '^sha256:[0-9a-f]{64}$'
        if (-not ($registryDigest -or $explicitLocalId)) {
            throw "Official requires a registry image digest (repository@sha256:...) or an explicit local image ID (-Image sha256:...)."
        }
        if ($selectedHardware -notin @("cpu", "vulkan", "cuda", "intel", "rocm")) {
            throw "Invalid Official hardware profile. Use cpu, vulkan, cuda, intel or rocm."
        }
    }
}

$effectiveContainer = if ($Mode -eq "Dev") { "${containerBaseName}-dev" } else { $containerBaseName }
$effectivePort = if ($Mode -eq "Dev") { $devPort } else { $prodPort }
$targetWebUrl = "http://${deployHost}:${effectivePort}/"
if (($Mode -eq "Official" -or $FrontendOnly) -and ($effectiveContainer -cnotmatch '^[a-zA-Z0-9][a-zA-Z0-9_.-]*$' -or $effectivePort -lt 1 -or $effectivePort -gt 65535)) {
    throw "Invalid deployment container name or web port."
}
if (($Mode -eq "Official" -or $FrontendOnly) -and ($remoteWorkdir -notmatch '^/[^/]' -or $remoteWorkdir -match '(^|/)\.\.?(/|$)')) {
    throw "DEPLOY_REMOTE_DIR must be an absolute deployment directory below the filesystem root."
}

Write-Success "Configuration loaded: Mode=$Mode, Target=$deployUser@$deployHost`:$deployPort, Container=$effectiveContainer, Port=$effectivePort, Hardware=$selectedHardware"

# ------------------------------------------------------------------------------
# SSH Adapter Setup (Adapter Pattern: Windows OpenSSH & ACL Enforcement)
# ------------------------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($sshKeyContent) -or $sshKeyContent -like "*PASTE_YOUR_OPENSSH*" -or $sshKeyContent -like "*REPLACE_WITH_YOUR_ACTUAL*") {
    throw "DEPLOY_SSH_KEY in '$EnvFile' contains default placeholder. Please provide a valid private key."
}

$tempKeyPath = [System.IO.Path]::GetTempFileName()
try {
    $cleanKey = $sshKeyContent.Replace("\n", "`n").Trim()
    [System.IO.File]::WriteAllText($tempKeyPath, ($cleanKey + "`n"), [System.Text.Encoding]::ASCII)
    
    # Restrict permissions on Windows so OpenSSH doesn't reject the key (UNPROTECTED PRIVATE KEY FILE error)
    & icacls.exe $tempKeyPath /inheritance:r /grant:r "$($env:USERNAME):(R)" | Out-Null

    function Clean-SshOutput($val) {
        if ($null -eq $val) { return "" }
        $str = ($val -join "`n")
        $str = [regex]::Replace($str, "\x1b\][^\x07\x1b]*[\x07\x1b\\]", "")
        $str = [regex]::Replace($str, "\x1b\[[0-9;]*[a-zA-Z]", "")
        return $str.Trim()
    }

    function ConvertTo-RemoteArgument([string]$Value) {
        return "'" + $Value.Replace("'", "'\''") + "'"
    }

    function New-RemoteScriptCommand([string]$File, [string[]]$Arguments, [string]$RunArguments = "") {
        $quotedArguments = ($Arguments | ForEach-Object { ConvertTo-RemoteArgument $_ }) -join " "
        $body = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $File))
        $body = ("set -- $quotedArguments $RunArguments`n" + $body).Replace("`r`n", "`n")
        $encodedBody = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($body))
        return ('remoteScript=$(mktemp) || exit 1; trap ''rm -f -- $remoteScript'' EXIT; trap ''exit 1'' HUP INT TERM; printf %s {0} | base64 -d > $remoteScript && sh $remoteScript' -f $encodedBody)
    }

    function Invoke-RemoteSsh([string]$cmd, [string]$Operation = "") {
        $cleanCmd = $cmd.Replace("`r`n", "`n")
        $sshArgs = @(
            "-i", $tempKeyPath,
            "-p", $deployPort,
            "-o", "ConnectTimeout=10",
            "-o", "ServerAliveInterval=15",
            "-o", "ServerAliveCountMax=3",
            "-o", "StrictHostKeyChecking=no",
            "-o", "UserKnownHostsFile=/dev/null",
            "-o", "LogLevel=ERROR",
            "$deployUser@$deployHost",
            $cleanCmd
        )
        $previousEap = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try {
            $output = & ssh @sshArgs
            $sshExitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $previousEap
        }
        if ($sshExitCode -ne 0) {
            if ($Operation) { throw "$Operation failed (SSH exit code $sshExitCode). See the remote diagnostics above." }
            throw "SSH command failed with exit code ${sshExitCode}: $cmd"
        }
        return (Clean-SshOutput $output)
    }

    function Push-RuntimeEnvFile([string]$OfficialRuntimePath = "") {
        # 正式容器的环境变量是硬编码在容器配置里的（含 REFERENCERAG_API_KEY）。
        # 若主机上已有从原容器导出的 env 快照，优先复用，避免重建后丢失配置。
        $snapshotArg = ""
        if ($OfficialRuntimePath) {
            $snapshotState = (Invoke-RemoteSsh "test -s /tmp/referencerag-prod.env && echo EXISTS || echo MISSING").Trim()
            if ($snapshotState -eq "EXISTS") {
                Write-Success "复用正式容器原有环境变量快照 /tmp/referencerag-prod.env"
                $snapshotArg = "--env-file /tmp/referencerag-prod.env"
            }
        }

        $runtimeEnvLines = @()
        if (-not $snapshotArg) {
            foreach ($k in $envMap.Keys) {
                if ($k -notlike "DEPLOY_*" -and $k -notlike "REMOTE_*" -and $k -ne "DOCKER_IMAGE" -and $k -ne "REFERENCERAG_MASTER_KEY" -and $k -ne "EXTRA_VOLUMES" -and $k -ne "EXTRA_DOCKER_ARGS") {
                    $v = $envMap[$k]
                    if (-not [string]::IsNullOrWhiteSpace($v)) {
                        $runtimeEnvLines += "$k=$v"
                    }
                }
            }
        }
        if ($OfficialRuntimePath -and $masterKey) {
            if ($masterKey -match '[\r\n]') { throw "Official master key must be a single line." }
            $runtimeEnvLines += @("MasterKey=$masterKey", "REFERENCERAG_API_KEY=$masterKey", "API_KEY=$masterKey")
        }

        if ($runtimeEnvLines.Count -eq 0) { return $snapshotArg }

        Invoke-RemoteSsh "mkdir -p -- $(ConvertTo-RemoteArgument $remoteWorkdir)" | Out-Null
        $runtimeEnvPath = if ($OfficialRuntimePath) { $OfficialRuntimePath } else { "$remoteWorkdir/.env.runtime" }
        $runtimeEnvArg = ConvertTo-RemoteArgument $runtimeEnvPath
        $envFileContent = ($runtimeEnvLines -join "`n") + "`n"
        $tempEnvPath = [System.IO.Path]::GetTempFileName()
        try {
            [System.IO.File]::WriteAllText($tempEnvPath, $envFileContent, [Text.UTF8Encoding]::new($false))
            $envStreamArgs = @(
                "-i", $tempKeyPath,
                "-p", "$deployPort",
                "-o", "ConnectTimeout=10",
                "-o", "ServerAliveInterval=15",
                "-o", "ServerAliveCountMax=3",
                "-o", "StrictHostKeyChecking=no",
                "-o", "UserKnownHostsFile=/dev/null",
                "-o", "LogLevel=ERROR",
                "$deployUser@$deployHost",
                "umask 077 && cat > $runtimeEnvArg && chmod 600 $runtimeEnvArg"
            )
            $envProc = Start-Process -FilePath "ssh" -ArgumentList $envStreamArgs -RedirectStandardInput $tempEnvPath -NoNewWindow -Wait -PassThru
            if ($envProc.ExitCode -eq 0) {
                return "$snapshotArg --env-file $runtimeEnvArg"
            } else {
                if ($OfficialRuntimePath) { throw "Failed to stream the Official runtime environment file." }
                Write-Warn "Failed to stream runtime environment file to $runtimeEnvPath"
                return ""
            }
        }
        finally {
            if (Test-Path $tempEnvPath) { Remove-Item $tempEnvPath -Force -ErrorAction SilentlyContinue }
        }
    }

    # --------------------------------------------------------------------------
    # Custom Remote Command Execution Mode
    # --------------------------------------------------------------------------
    if ($RemoteExec) {
        Write-Step "Executing remote command: $RemoteExec"
        $execOutput = Invoke-RemoteSsh $RemoteExec
        Write-Host $execOutput
        return
    }

    # --------------------------------------------------------------------------
    # Connectivity & Hardware Check Mode (-CheckOnly)
    # --------------------------------------------------------------------------
    if ($CheckOnly) {
        Write-Step "State [PROBING]: Probing remote host connectivity and runtime environment..."
        $uptime = Invoke-RemoteSsh "uptime"
        Write-Host " Host Uptime: $uptime" -ForegroundColor Green

        $dockerVer = Invoke-RemoteSsh "docker --version 2>/dev/null || echo 'Docker not installed'"
        Write-Host " Docker: $dockerVer" -ForegroundColor Green

        $gpuProbe = Invoke-RemoteSsh "if command -v nvidia-smi >/dev/null 2>&1; then nvidia-smi --query-gpu=name,driver_version,memory.total --format=csv,noheader; elif [ -d /dev/dri ]; then echo DRI Render Devices: `$(ls /dev/dri 2>/dev/null | tr '\n' ' '); else echo 'CPU-Only Environment'; fi"
        Write-Host " Hardware Acceleration Probe: $gpuProbe" -ForegroundColor Green

        $ps = Invoke-RemoteSsh "docker ps -a --filter name=$effectiveContainer"
        Write-Host "`nContainer Status ($effectiveContainer):" -ForegroundColor Cyan
        Write-Host $ps
        Write-Success "Connectivity and environment probe completed successfully!"
        return
    }

    # ==========================================================================
    # Strategy 1: Frontend hot sync
    # ==========================================================================
    if ($FrontendOnly) {
        if (-not $Force -and (Test-Path ".git")) {
            $changedBackend = @(& git status --porcelain 2>$null | Where-Object {
                $line = $_.Trim()
                if (-not $line) { return $false }
                $filePart = $line.Substring(2).Trim()
                if ($filePart -match ' -> ') { $filePart = ($filePart -split ' -> ')[-1].Trim() }
                return ($filePart -match '\.(cs|csproj|slnx?|props|targets)$' -and $filePart -notmatch '^Business/ReferenceRAG\.Business/wwwroot/')
            })
            if ($changedBackend.Count -gt 0) {
                throw "G-REL-1 Guard: -FrontendOnly refused because backend source files have uncommitted changes ($($changedBackend.Count) files, e.g. $($changedBackend[0])). Run full Dev deploy (-Mode Dev) or pass -Force if intentional."
            }
        }
        Write-Step "[HotSync] Packaging tracked frontend runtime assets..."
        $feDir = "Business/ReferenceRAG.Business/wwwroot"
        $trackedFrontend = @(& git -c core.quotepath=false ls-files --cached -- "$feDir/")
        if ($LASTEXITCODE -ne 0) { throw "Cannot list tracked frontend assets." }
        $frontendFiles = @($trackedFrontend | ForEach-Object {
            $relative = $_.Substring($feDir.Length + 1)
            if ($relative -notmatch '(^|/)(\.[^/]*|node_modules|tests)(/|$)|^(check\.mjs|package(-lock)?\.json)$' -and
                (Test-Path -LiteralPath $_ -PathType Leaf)) {
                if ($relative -match '["\\\x00-\x1f]' -or ((Get-Item -LiteralPath $_).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "Unsupported frontend asset path in tracked files."
                }
                "./$relative"
            }
        })
        if ("./index.html" -notin $frontendFiles -or "./app.js" -notin $frontendFiles) {
            throw "The frontend asset list is missing index.html or app.js."
        }

        $feBundle = [IO.Path]::GetTempFileName()
        $feFileList = $null
        try {
            $feFileList = [IO.Path]::GetTempFileName()
            [IO.File]::WriteAllText($feFileList, ($frontendFiles -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
            & tar.exe -czf $feBundle -C $feDir -T $feFileList
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to create frontend bundle from '$feDir'"
            }

            $remoteFeTarget = "$remoteWorkdir/$feDir"
            $feCommand = New-RemoteScriptCommand "deploy-frontend.sh" @($Mode, $effectiveContainer, $effectivePort, $remoteFeTarget, $remoteWorkdir)
            $feStreamArgs = @(
                "-i", $tempKeyPath,
                "-p", "$deployPort",
                "-o", "ConnectTimeout=10",
                "-o", "ServerAliveInterval=15",
                "-o", "ServerAliveCountMax=3",
                "-o", "StrictHostKeyChecking=no",
                "-o", "UserKnownHostsFile=/dev/null",
                "-o", "LogLevel=ERROR",
                "$deployUser@$deployHost",
                $feCommand
            )
            $feProc = Start-Process -FilePath "ssh" -ArgumentList $feStreamArgs -RedirectStandardInput $feBundle -NoNewWindow -Wait -PassThru
            if ($feProc.ExitCode -ne 0) {
                throw "Frontend sync or HTTP verification failed (SSH exit code $($feProc.ExitCode))."
            }

            Write-Success "Frontend hot-sync verified: $targetWebUrl"
            return
        }
        finally {
            Remove-Item -LiteralPath $feBundle -Force -ErrorAction SilentlyContinue
            if ($feFileList) { Remove-Item -LiteralPath $feFileList -Force -ErrorAction SilentlyContinue }
        }
    }

    # ==========================================================================
    # Strategy 2: Fast Development Pipeline (Decoupled Sync + JIT Image Build)
    # ==========================================================================
    if ($Mode -eq "Dev") {
        $devLock = ConvertTo-RemoteArgument "$remoteWorkdir/.deploy-$effectiveContainer.lock"
        # ----------------------------------------------------------------------
        # State 2: Code Sync (Strategy Pattern: Auto / GitArchive / Direct)
        # ----------------------------------------------------------------------
        $effectiveSync = $SyncMethod
        if ($SyncMethod -eq "Auto") {
            $hasGit = Test-Path ".git"
            if ($hasGit) {
                $gitStatus = (& git status --porcelain 2>&1)
                if ([string]::IsNullOrWhiteSpace($gitStatus)) {
                    $effectiveSync = "GitArchive"
                    $commitHash = (& git rev-parse --short HEAD 2>&1)
                    Write-Success "Adaptive Sync: Clean Git tree -> selected [GitArchive] strategy ($commitHash)"
                } else {
                    $effectiveSync = "Direct"
                    $dirtyCount = ($gitStatus -split "`r?`n" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count
                    Write-Warn "Adaptive Sync: Detected $dirtyCount uncommitted changes -> selected [Direct] strategy"
                }
            } else {
                $effectiveSync = "Direct"
                Write-Success "Adaptive Sync: Non-git workspace -> selected [Direct] strategy"
            }
        }

        $localBundle = "rag-bundle-$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()).tar.gz"
        try {
            if ($effectiveSync -eq "Direct") {
                Write-Step "1/5 [Sync - Direct] Packaging working tree via native tar (excluding models, data, and build artifacts)..."
                # Exclude huge models, databases, build outputs, and private credentials
                & tar.exe -czf $localBundle `
                    --exclude=.git `
                    --exclude=bin `
                    --exclude=obj `
                    --exclude=models `
                    --exclude=data `
                    --exclude=data-dev `
                    --exclude=logs `
                    --exclude=artifacts `
                    --exclude=test-vault `
                    --exclude=*.onnx `
                    --exclude=*.gguf `
                    --exclude=*.bin `
                    --exclude=*.tmp `
                    --exclude=*.tar.gz `
                    --exclude=*.zip `
                    Directory.Build.props Directory.Packages.props nuget.config packages Infrastructure Business Host support
                if ($LASTEXITCODE -ne 0 -or -not (Test-Path $localBundle)) {
                    throw "Failed to create direct workspace bundle at $localBundle"
                }
            }
            elseif ($effectiveSync -eq "GitArchive") {
                Write-Step "1/5 [Sync - GitArchive] Bundling clean HEAD commit archive..."
                & git archive --format=tar.gz --output=$localBundle HEAD
                if ($LASTEXITCODE -ne 0 -or -not (Test-Path $localBundle)) {
                    throw "Failed to create Git archive bundle at $localBundle"
                }
            }

            Write-Step "2/5 [Transfer] Streaming bundle to $deployUser@$deployHost`:$remoteWorkdir..."
            $remoteWorkdirArg = ConvertTo-RemoteArgument $remoteWorkdir
            Invoke-RemoteSsh "mkdir -p -- $remoteWorkdirArg"
            $streamArgs = @(
                "-i", $tempKeyPath,
                "-p", "$deployPort",
                "-o", "StrictHostKeyChecking=no",
                "-o", "UserKnownHostsFile=/dev/null",
                "-o", "LogLevel=ERROR",
                "$deployUser@$deployHost",
                "flock -n $devLock tar -xzf - -C $remoteWorkdirArg"
            )
            $streamProc = Start-Process -FilePath "ssh" -ArgumentList $streamArgs -RedirectStandardInput $localBundle -NoNewWindow -Wait -PassThru
            if ($streamProc.ExitCode -ne 0) {
                throw "SSH streaming extraction failed with exit code $($streamProc.ExitCode)"
            }
            Write-Success "Workspace synchronized to $remoteWorkdir successfully!"
        }
        finally {
            if (Test-Path $localBundle) { Remove-Item $localBundle -Force -ErrorAction SilentlyContinue }
        }

        if ($SyncOnly) {
            Write-Success "SyncOnly requested. Workspace successfully synchronized to $remoteWorkdir."
            return
        }

        # ----------------------------------------------------------------------
        # State 3: Fast JIT Docker Build
        # ----------------------------------------------------------------------
        $devImage = "${containerBaseName}:dev-${selectedHardware}"
        if (-not $SkipBuild) {
            Write-Step "3/5 [Build] Compiling dev container image ($devImage) on remote host..."
            $dockerfileToUse = switch ($selectedHardware) {
                "cuda"  { "$remoteWorkdir/support/deploy/docker/Dockerfile.cuda" }
                "intel" { "$remoteWorkdir/support/deploy/docker/Dockerfile.intel" }
                "rocm"  { "$remoteWorkdir/support/deploy/docker/Dockerfile.rocm" }
                "vulkan" { "$remoteWorkdir/support/deploy/docker/Dockerfile.dev" }
                default { "$remoteWorkdir/support/deploy/docker/Dockerfile.dev" }
            }
            $dockerfileArg = ConvertTo-RemoteArgument $dockerfileToUse
            Invoke-RemoteSsh "flock -n $devLock docker build $versionBuildArgs -f $dockerfileArg -t $devImage $remoteWorkdirArg"
            Write-Success "Dev image ($devImage) built successfully!"
        } else {
            Write-Step "3/5 [Build] Skipping container build (-SkipBuild specified)."
        }

        # ----------------------------------------------------------------------
        # State 4: Launch Dev Container
        # ----------------------------------------------------------------------
        Write-Step "4/5 [Deploy] Starting development container ($effectiveContainer on port $devPort)..."
        # Ensure remote directories exist
        Invoke-RemoteSsh "mkdir -p $remoteModelsDir $remoteSourcesDir"

        # Hardware-specific execution arguments (Strategy Pattern)
        $hwArgs = switch ($selectedHardware) {
            "cuda" {
                "--gpus all -e NVIDIA_VISIBLE_DEVICES=all -e NVIDIA_DRIVER_CAPABILITIES=compute,utility"
            }
            "intel" {
                "--device /dev/dri:/dev/dri --group-add video --group-add render"
            }
            "vulkan" {
                # Lightweight universal image (Dockerfile.dev, no rocblas death-weight) + DRI passthrough for Vulkan GPU (AMD/Intel)
                "--device /dev/dri:/dev/dri --group-add video --group-add render"
            }
            "rocm" {
                "--device /dev/kfd:/dev/kfd --device /dev/dri:/dev/dri --group-add video --group-add render"
            }
            default {
                # Universal CPU + Vulkan (device mount if /dev/dri exists on host)
                ""
            }
        }

        $envFileArg = Push-RuntimeEnvFile
        $masterKeyEnv = if ($masterKey) { "-e MasterKey=$masterKey -e REFERENCERAG_API_KEY=$masterKey -e API_KEY=$masterKey" } else { "" }

        # Three-volume mount strategy + live frontend mount for zero-rebuild updates
        $runCmd = @"
exec 9>$devLock
flock -n 9 || exit 1
docker rm -f $effectiveContainer 2>/dev/null || true
docker run -d \
  --name $effectiveContainer \
  --restart unless-stopped \
  -p ${devPort}:5000 \
  $hwArgs \
  $envFileArg \
  $extraDockerArgs \
  -e ASPNETCORE_ENVIRONMENT=Development \
  -e DataPath=/app/data \
  -e LogsPath=/app/logs \
  -e ReferenceRAG__Service__port=5000 \
  -e ReferenceRAG__Service__host=0.0.0.0 \
  -e SwaggerEnabled=true \
  -e DOTNET_USE_POLLING_FILE_WATCHER=true \
  $masterKeyEnv \
  -v ${effectiveContainer}-data:/app/data \
  -v ${remoteModelsDir}:/app/models \
  -v ${remoteSourcesDir}:/app/sources \
  -v ${remoteWorkdir}/Business/ReferenceRAG.Business/wwwroot:/app/wwwroot \
  $extraVolumes \
  $devImage
"@
        Invoke-RemoteSsh $runCmd "Dev container launch"
        Write-Success "Development container launched with live volume mounts!"

        # ----------------------------------------------------------------------
        # State 5: Health Check & Smoke Probe
        # ----------------------------------------------------------------------
        if (-not $NoHealthCheck) {
            Write-Step "5/5 [Verify] Probing container health on http://127.0.0.1:${devPort}/api/system/health..."
            $maxWaitSec = 35
            $waited = 0
            $isHealthy = $false

            while ($waited -lt $maxWaitSec) {
                Start-Sleep -Seconds 2
                $waited += 2
                try {
                    $cState = (Invoke-RemoteSsh "docker inspect --format '{{.State.Status}}' $effectiveContainer 2>/dev/null").Trim()
                    if ($cState -eq "restarting" -or $cState -eq "exited") {
                        Write-Warn "Container entered '$cState' state. Recent logs:"
                        Invoke-RemoteSsh "docker logs --tail 25 $effectiveContainer"
                        throw "Container failed to run (State: $cState)"
                    }
                    $hStatus = (Invoke-RemoteSsh "docker inspect --format '{{.State.Health.Status}}' $effectiveContainer 2>/dev/null").Trim()
                    if ($hStatus -eq "healthy") {
                        $isHealthy = $true
                        break
                    }

                    # Fallback HTTP probe via curl
                    $httpCode = (Invoke-RemoteSsh "curl -s --noproxy '*' --max-time 2 -o /dev/null -w '%{http_code}' http://127.0.0.1:${devPort}/api/system/health 2>/dev/null || true").Trim()
                    if ($httpCode -eq "200") {
                        $isHealthy = $true
                        break
                    }
                } catch {
                    if ($_.Exception.Message -match "Container failed to run") { throw $_ }
                }
            }

            if ($isHealthy) {
                Write-Success "ReferenceRAG is healthy and responding!"
                # G-REL-1 Post-Deploy Contract Parity Smoke Check (never logs credentials)
                try {
                    $probeApiKey = if ($masterKey) { $masterKey } elseif ($envMap["REFERENCERAG_API_KEY"]) { $envMap["REFERENCERAG_API_KEY"] } elseif ($envMap["API_KEY"]) { $envMap["API_KEY"] } else { "" }
                    $headerArg = if ($probeApiKey) { "-H `"X-API-Key: $probeApiKey`"" } else { "" }
                    $metaProbe = Invoke-RemoteSsh "curl -sf --max-time 8 $headerArg http://127.0.0.1:${devPort}/api/apikeys/meta-catalog 2>/dev/null || true"
                    if ($metaProbe -and $metaProbe -match '"code"\s*:\s*"ocr"') {
                        Write-Success "G-REL-1 Parity Check: /api/apikeys/meta-catalog exposes 'ocr' module & catalogDigest."
                    } elseif ($metaProbe) {
                        Write-Warn "G-REL-1 Warning: /api/apikeys/meta-catalog responded without 'ocr' module."
                    } else {
                        Write-Warn "G-REL-1 Info: /api/apikeys/meta-catalog probe skipped or requires authenticated key."
                    }
                    $ocrCapCode = (Invoke-RemoteSsh "curl -s --max-time 8 -o /dev/null -w '%{http_code}' $headerArg http://127.0.0.1:${devPort}/api/ocr/capabilities 2>/dev/null || true").Trim()
                    Write-Success "OCR Capabilities endpoint HTTP status: $ocrCapCode"
                } catch {
                    Write-Warn "G-REL-1 Post-deploy contract probe encountered non-fatal error: $($_.Exception.Message)"
                }
            } else {
                throw "Dev container did not reach healthy status after the health check window. Inspect container '$effectiveContainer' on the deployment host."
            }
        }

        # ----------------------------------------------------------------------
        # State 6: Test Dataset Synchronization (-SyncDataset <Smoke|Core|Full>)
        # ----------------------------------------------------------------------
        $effectiveDataset = if ($PSBoundParameters.ContainsKey('SyncDataset')) { $SyncDataset } elseif ($envMap["TEST_DATASET_TIER"]) { $envMap["TEST_DATASET_TIER"] } else { "None" }
        if ($effectiveDataset -ne "None") {
            Write-Step "6/6 [Dataset] Synchronizing '$effectiveDataset' tier test corpus to $remoteSourcesDir..."
            $tierName = $effectiveDataset.ToLower()
            $tierPath = Join-Path $RepoRoot "env/data-prepared/$tierName"

            if (-not (Test-Path $tierPath)) {
                Write-Warn "Prepared dataset for '$tierName' not found. Executing normalizer (scripts/prepare-test-corpus.mjs)..."
                & node (Join-Path $RepoRoot "scripts/prepare-test-corpus.mjs")
            }

            if (Test-Path $tierPath) {
                $dsBundle = "dataset-$tierName-$([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()).tar.gz"
                try {
                    & tar.exe -czf $dsBundle -C $tierPath .
                    if ($LASTEXITCODE -eq 0 -and (Test-Path $dsBundle)) {
                        $remoteTierDir = "$remoteSourcesDir/$tierName"
                        Invoke-RemoteSsh "mkdir -p $remoteTierDir"
                        
                        $dsStreamArgs = @(
                            "-i", $tempKeyPath,
                            "-p", "$deployPort",
                            "-o", "StrictHostKeyChecking=no",
                            "-o", "UserKnownHostsFile=/dev/null",
                            "-o", "LogLevel=ERROR",
                            "$deployUser@$deployHost",
                            "tar -xzf - -C $remoteTierDir && chmod -R 755 $remoteTierDir"
                        )
                        $dsProc = Start-Process -FilePath "ssh" -ArgumentList $dsStreamArgs -RedirectStandardInput $dsBundle -NoNewWindow -Wait -PassThru
                        if ($dsProc.ExitCode -eq 0) {
                            $fileCount = (Invoke-RemoteSsh "find $remoteTierDir -type f | wc -l").Trim()
                            Write-Success "Dataset tier [$effectiveDataset] synchronized successfully ($fileCount files in $remoteTierDir)!"
                        } else {
                            Write-Warn "Dataset stream extraction failed with exit code $($dsProc.ExitCode)"
                        }
                    }
                }
                finally {
                    if (Test-Path $dsBundle) { Remove-Item $dsBundle -Force -ErrorAction SilentlyContinue }
                }
            } else {
                Write-Warn "Unable to find prepared dataset directory at '$tierPath'."
            }
        }

        Write-Step "Dev Deployment Completed Successfully!"
        Write-Host " Dev Web URL : $targetWebUrl" -ForegroundColor Green
        Write-Host " Swagger Docs: ${targetWebUrl}swagger" -ForegroundColor Cyan
        Write-Host " Notice      : Production container remains completely isolated and untouched." -ForegroundColor Yellow
        return
    }

    # ==========================================================================
    # Strategy 3: Official immutable image deployment
    # ==========================================================================
    if ($Mode -eq "Official") {
        Write-Step "Deploying immutable image $dockerImage to $effectiveContainer..."
        $mountArgs = @("${remoteDataDir}:/app/data", "${remoteModelsDir}:/app/models", "${remoteSourcesDir}:/app/sources")
        $mountArgs = ($mountArgs | ForEach-Object { "-v $(ConvertTo-RemoteArgument $_)" }) -join " "
        $quotedDirectories = (@($remoteWorkdir, $remoteModelsDir, $remoteSourcesDir) | ForEach-Object { ConvertTo-RemoteArgument $_ }) -join " "
        Invoke-RemoteSsh "mkdir -p -- $quotedDirectories" "Official directory preparation" | Out-Null

        $hwArgs = switch ($selectedHardware) {
            "cuda" {
                "--gpus all -e NVIDIA_VISIBLE_DEVICES=all -e NVIDIA_DRIVER_CAPABILITIES=compute,utility"
            }
            "intel" {
                "--device /dev/dri:/dev/dri --group-add video --group-add render"
            }
            "vulkan" {
                "--device /dev/dri:/dev/dri --group-add video --group-add render"
            }
            "rocm" {
                "--device /dev/kfd:/dev/kfd --device /dev/dri:/dev/dri --group-add video --group-add render"
            }
            default { "" }
        }

        $operationId = [guid]::NewGuid().ToString("N")
        $officialRuntimePath = "$remoteWorkdir/.env.official-$operationId"
        $imageVariant = if ($selectedHardware -eq "vulkan") { "cpu" } else { $selectedHardware }
        try {
            $envFileArg = Push-RuntimeEnvFile $officialRuntimePath
            $runArguments = @"
--restart unless-stopped -p ${prodPort}:5000 $hwArgs $envFileArg $extraDockerArgs -e ASPNETCORE_ENVIRONMENT=Production -e DataPath=/app/data -e LogsPath=/app/logs -e ReferenceRAG__Service__port=5000 -e ReferenceRAG__Service__host=0.0.0.0 -e SwaggerEnabled=true -e DOTNET_USE_POLLING_FILE_WATCHER=true $mountArgs $extraVolumes
"@
            $officialCommand = New-RemoteScriptCommand "deploy-official.sh" @($effectiveContainer, $prodPort, $imageVariant, $dockerImage, "$remoteWorkdir/.deploy-$effectiveContainer.lock", $operationId) $runArguments.Trim()
            Write-Host (Invoke-RemoteSsh $officialCommand "Official deployment")
        }
        finally {
            try {
                Invoke-RemoteSsh "rm -f -- $(ConvertTo-RemoteArgument $officialRuntimePath)" "Official runtime environment cleanup" | Out-Null
            }
            catch { Write-Warn "Could not clean up the permission-restricted Official runtime environment file." }
        }

        Write-Step "Official Production Deployment Completed Successfully!"
        Write-Host " Production Web URL: $targetWebUrl" -ForegroundColor Green
    }
}
finally {
    if (Test-Path $tempKeyPath) {
        # 临时密钥此前用 icacls 收紧了 ACL（仅读取权限），需先恢复继承权限才能删除。
        & icacls.exe $tempKeyPath /reset | Out-Null
        Remove-Item -Path $tempKeyPath -Force -ErrorAction SilentlyContinue
        if (Test-Path $tempKeyPath) {
            [System.IO.File]::Delete($tempKeyPath)
        }
    }
    if ($null -ne $RemovedDuplicateEnvValues) {
        foreach ($dupName in $RemovedDuplicateEnvValues.Keys) {
            Set-Item -Path "Env:$dupName" -Value $RemovedDuplicateEnvValues[$dupName] -ErrorAction SilentlyContinue
        }
        $RemovedDuplicateEnvValues = $null
    }
}
