param(
    [string]$ScratchRoot = $env:REDLEAF_SCRATCH_DIR
)

# Scratch fixture tests for the bounded retention of .rebuild-staging run directories:
# rebuild.ps1's prune (newest 3 kept, current kept, unfinished requests kept, StageOnly stages kept
# for 24 h, junctions never followed) and deploy-staged.ps1's removal of the stage it promoted
# (a failed deployment keeps it). Nothing here stops, starts or calls a real process or service:
# the fixture's desktop helper replaces every process and network command.

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($ScratchRoot)) {
    throw 'ScratchRoot or REDLEAF_SCRATCH_DIR is required.'
}

function Resolve-TestFinalPath {
    # The deployment source guard compares the fixture checkout with Git's toplevel, which Git reports
    # past any subst drive or junction; a discussion scratch folder is often reached through one.
    param([Parameter(Mandatory)][string]$Path)
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $drive = [IO.Path]::GetPathRoot($full).TrimEnd('\')
    $mapping = @(subst | Where-Object { $_ -like "$drive\: => *" }) | Select-Object -First 1
    if ($mapping) {
        $target = ($mapping -split ' => ', 2)[1].TrimEnd('\')
        return Resolve-TestFinalPath ($target + $full.Substring($drive.Length))
    }
    for ($part = $full; $part; $part = [IO.Path]::GetDirectoryName($part)) {
        $item = Get-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $item.Target) {
            $target = @($item.Target)[0]
            if (-not [IO.Path]::IsPathRooted($target)) { $target = Join-Path ([IO.Path]::GetDirectoryName($part)) $target }
            return Resolve-TestFinalPath ($target.TrimEnd('\') + $full.Substring($part.Length))
        }
    }
    return $full
}

$repositoryRoot = Split-Path -Parent $PSScriptRoot
New-Item -ItemType Directory -Path $ScratchRoot -Force | Out-Null
$scratchPath = Resolve-TestFinalPath $ScratchRoot
$testPath = [IO.Path]::GetFullPath(
    (Join-Path $scratchPath ('redcompute-stage-retention-' + [Guid]::NewGuid().ToString('N'))))
if (-not $testPath.StartsWith($scratchPath + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing unexpected stage retention test path: $testPath"
}

. (Join-Path $repositoryRoot 'scripts\rebuild-stage-retention.ps1')

$compute = Join-Path $testPath 'redcompute'
$packages = Join-Path $testPath 'redbamboo-packages'
$releaseRoot = Join-Path $compute 'src\RedCompute.App\bin\Release'
$stageRoot = Join-Path $releaseRoot '.rebuild-staging'
$receiptRoot = Join-Path $releaseRoot '.rebuild-receipts'
$backupRoot = Join-Path $releaseRoot '.rebuild-backups'
$liveDirectory = Join-Path $releaseRoot 'net9.0-windows'
$leafReceiptRoot = Join-Path $testPath 'redleaf\src\RedLeaf.App\bin\Release\.rebuild-receipts'
$outside = Join-Path $testPath 'outside'

function Assert-Test {
    param([Parameter(Mandatory)][bool]$Condition, [Parameter(Mandatory)][string]$Message)
    if (-not $Condition) { throw $Message }
}

function Set-TestFile {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Value)
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($Path)) -Force | Out-Null
    [IO.File]::WriteAllText($Path, $Value)
}

function Write-TestJson {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][object]$Value)
    New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($Path)) -Force | Out-Null
    $Value | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $Path -Encoding UTF8
}

function Get-TestRunId {
    param([Parameter(Mandatory)][DateTime]$At, [Parameter(Mandatory)][int]$Suffix)
    $At.ToString('yyyyMMdd-HHmmss-fff') + '-' + ('{0:x8}' -f $Suffix)
}

function New-TestStage {
    param([Parameter(Mandatory)][string]$RunId)
    $directory = Join-Path (Join-Path $stageRoot $RunId) 'net9.0-windows'
    foreach ($file in @('RedCompute.exe', 'RedCompute.dll', 'RedBamboo.AppHost.dll')) {
        Set-TestFile (Join-Path $directory $file) "$RunId $file"
    }
    Set-TestFile (Join-Path (Join-Path $stageRoot $RunId) 'artifacts\obj\deep\file.txt') $RunId
    return $directory
}

function Test-Stage {
    param([Parameter(Mandatory)][string]$RunId)
    Test-Path -LiteralPath (Join-Path $stageRoot $RunId)
}

function New-ComputeRequest {
    param([Parameter(Mandatory)][string]$RunId, [string]$ReceiptState, [switch]$Unreadable)
    $requestPath = Join-Path $receiptRoot "redcompute-rebuild-$RunId.request.json"
    if ($Unreadable) {
        Set-TestFile $requestPath '{ not json'
    } else {
        Write-TestJson $requestPath ([ordered]@{
            runId = $RunId
            stageDirectory = Join-Path (Join-Path $stageRoot $RunId) 'net9.0-windows'
            receiptPath = Join-Path $receiptRoot "redcompute-rebuild-$RunId.json"
        })
    }
    if ($ReceiptState) {
        Write-TestJson (Join-Path $receiptRoot "redcompute-rebuild-$RunId.json") @{ runId = $RunId; state = $ReceiptState }
    }
}

function Clear-Stages {
    foreach ($root in @($stageRoot, $receiptRoot, $leafReceiptRoot, $outside, $backupRoot, $liveDirectory)) {
        if (Test-Path -LiteralPath $root) { Remove-RedComputeTreeWithoutLinks -Path $root }
    }
    New-Item -ItemType Directory -Path $stageRoot, $receiptRoot, $leafReceiptRoot, $outside -Force | Out-Null
}

function Invoke-Git {
    param([string[]]$Arguments)
    & git @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Fixture Git failed: $Arguments" }
}

function New-GitFixture {
    param([string]$Path)
    Invoke-Git @('-C', $Path, 'init', '--quiet', '--initial-branch=main')
    Invoke-Git @('-C', $Path, 'add', '--all')
    Invoke-Git @('-C', $Path, '-c', 'user.name=Stage Retention Fixture', '-c', 'user.email=fixture@example.invalid',
        '-c', 'commit.gpgSign=false', '-c', 'core.hooksPath=./no-hooks', 'commit', '--quiet', '-m', 'Fixture')
}

# The desktop helper the fixture checkouts load: tree manifest and mirror helpers that work on plain
# folders, and replacements for every process, network and kernel command deploy-staged.ps1 calls.
$fixtureHelper = @'
function Get-RedBambooFileSha256 { param([string]$Path) (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash }
function Get-RedBambooTreeManifest {
    param([string]$Directory)
    $root = [IO.Path]::GetFullPath($Directory).TrimEnd('\') + '\'
    foreach ($file in @(Get-ChildItem -LiteralPath $Directory -File -Recurse -Force | Sort-Object FullName)) {
        [pscustomobject]@{ path = $file.FullName.Substring($root.Length); sha256 = Get-RedBambooFileSha256 $file.FullName }
    }
}
function Assert-RedBambooTreeManifest {
    param([string]$Directory, [object[]]$ExpectedManifest)
    if ($env:REDCOMPUTE_FIXTURE_FAIL_LIVE -eq '1' -and
        [IO.Path]::GetFileName([IO.Path]::GetFullPath($Directory).TrimEnd('\')) -eq 'net9.0-windows' -and
        [IO.Path]::GetFileName([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Directory).TrimEnd('\'))) -eq 'Release' -and
        ($ExpectedManifest | Where-Object { $_.path -eq 'candidate.marker' })) {
        throw 'fixture: candidate verification failed'
    }
    $actual = (@(Get-RedBambooTreeManifest $Directory) | ForEach-Object { "$($_.path)|$($_.sha256)" }) -join "`n"
    $expected = (@($ExpectedManifest) | Sort-Object path | ForEach-Object { "$($_.path)|$($_.sha256)" }) -join "`n"
    $actualSorted = (@($actual -split "`n") | Sort-Object) -join "`n"
    $expectedSorted = (@($expected -split "`n") | Sort-Object) -join "`n"
    if ($actualSorted -cne $expectedSorted) { throw "fixture: manifest mismatch in $Directory" }
}
function Invoke-RedBambooMirrorTree {
    param([string]$Source, [string]$Destination, [int]$RetryCount, [int]$RetryWaitSeconds)
    New-Item -ItemType Directory -Path $Destination -Force | Out-Null
    Get-ChildItem -LiteralPath $Destination -Force | Remove-Item -Recurse -Force
    Get-ChildItem -LiteralPath $Source -Force | Copy-Item -Destination $Destination -Recurse -Force
}
function Enter-RedBambooDeploymentLock {
    param([string]$Path)
    [IO.File]::Open($Path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
}
function Invoke-RestMethod { [pscustomobject]@{ ok = $true } }
function Invoke-WebRequest { throw 'fixture: no HTTP' }
function Get-Process { }
function Get-NetTCPConnection { }
function Stop-Process { throw 'fixture: must not stop a process' }
function Start-Process { throw 'fixture: must not start a process' }
'@

New-Item -ItemType Directory -Path $testPath -Force | Out-Null
try {
    # Fixture checkouts on main, so the deployment source guard admits them.
    foreach ($file in @('rebuild.ps1', 'deploy-staged.ps1', 'scripts\assert-deployment-source.ps1',
            'scripts\prepared-stage-source.ps1', 'scripts\rebuild-stage-retention.ps1')) {
        $target = Join-Path $compute $file
        New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($target)) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $repositoryRoot $file) -Destination $target
    }
    Set-TestFile (Join-Path $packages 'dotnet\desktop-process.ps1') $fixtureHelper
    New-GitFixture $compute
    New-GitFixture $packages

    $now = Get-Date
    $old = $now.AddDays(-20)
    # Over 24 hours old, so only an unfinished request keeps it, and under the 7 days that make one abandoned.
    $pending = $now.AddDays(-3)

    Write-Host '=== prune: rules ==='
    Clear-Stages
    $plainOld = Get-TestRunId $old.AddHours(1) 1
    $pendingNoReceipt = Get-TestRunId $pending.AddHours(2) 2
    $pendingAccepted = Get-TestRunId $pending.AddHours(3) 3
    $finishedSucceeded = Get-TestRunId $old.AddHours(4) 4
    $finishedFailed = Get-TestRunId $old.AddHours(5) 5
    $pendingSuite = Get-TestRunId $pending.AddHours(6) 6
    $withJunction = Get-TestRunId $old.AddHours(7) 7
    $redirectedRun = Get-TestRunId $old.AddHours(8) 8
    $currentRun = Get-TestRunId $old.AddHours(9) 9
    $unreadableRequest = Get-TestRunId $pending.AddHours(10) 10
    $abandonedNoReceipt = Get-TestRunId $old.AddHours(11) 21
    $abandonedAccepted = Get-TestRunId $old.AddHours(12) 22
    $abandonedSuite = Get-TestRunId $old.AddHours(13) 23
    $olderThanDay = Get-TestRunId $now.AddHours(-30) 11
    $freshStageOnly = Get-TestRunId $now.AddHours(-5) 12
    $newest = @(
        (Get-TestRunId $now.AddHours(-3) 13),
        (Get-TestRunId $now.AddHours(-2) 14),
        (Get-TestRunId $now.AddHours(-1) 15))

    foreach ($runId in @($plainOld, $pendingNoReceipt, $pendingAccepted, $finishedSucceeded, $finishedFailed,
            $pendingSuite, $withJunction, $currentRun, $unreadableRequest, $olderThanDay, $freshStageOnly,
            $abandonedNoReceipt, $abandonedAccepted, $abandonedSuite) + $newest) {
        New-TestStage $runId | Out-Null
    }
    New-Item -ItemType Directory -Path (Join-Path $stageRoot 'leaf-test\net9.0-windows') -Force | Out-Null
    New-ComputeRequest $pendingNoReceipt
    New-ComputeRequest $pendingAccepted -ReceiptState 'accepted'
    New-ComputeRequest $finishedSucceeded -ReceiptState 'succeeded'
    New-ComputeRequest $finishedFailed -ReceiptState 'failed'
    New-ComputeRequest $unreadableRequest -Unreadable
    # Requests older than 7 days that never finished were abandoned; they protect nothing, except that
    # the current run is still kept.
    New-ComputeRequest $abandonedNoReceipt
    New-ComputeRequest $abandonedAccepted -ReceiptState 'accepted'
    New-ComputeRequest $currentRun
    Write-TestJson (Join-Path $leafReceiptRoot "redleaf-rebuild-$abandonedSuite.request.json") ([ordered]@{
        runId = $abandonedSuite
        computeStageDirectory = Join-Path (Join-Path $stageRoot $abandonedSuite) 'net9.0-windows'
    })
    # A RedLeaf suite request staged this RedCompute stage and has not finished.
    Write-TestJson (Join-Path $leafReceiptRoot "redleaf-rebuild-$pendingSuite.request.json") ([ordered]@{
        runId = $pendingSuite
        computeStageDirectory = Join-Path (Join-Path $stageRoot $pendingSuite) 'net9.0-windows'
    })
    # A finished suite request does not protect its stage.
    Write-TestJson (Join-Path $leafReceiptRoot "redleaf-rebuild-$plainOld.request.json") ([ordered]@{
        runId = $plainOld
        computeStageDirectory = Join-Path (Join-Path $stageRoot $plainOld) 'net9.0-windows'
    })
    Write-TestJson (Join-Path $leafReceiptRoot "redleaf-rebuild-$plainOld.json") @{ state = 'succeeded' }

    # A junction inside an old stage, and an old run directory that is itself a junction.
    $insideTarget = Join-Path $outside 'inside-target'
    $runTarget = Join-Path $outside 'run-target'
    Set-TestFile (Join-Path $insideTarget 'sentinel.txt') 'keep'
    Set-TestFile (Join-Path $runTarget 'net9.0-windows\RedCompute.dll') 'keep'
    New-Item -ItemType Junction -Path (Join-Path $stageRoot "$withJunction\net9.0-windows\linked") `
        -Target $insideTarget | Out-Null
    New-Item -ItemType Junction -Path (Join-Path $stageRoot $redirectedRun) -Target $runTarget | Out-Null

    $removed = @(Invoke-RedComputeStageRetention -RepositoryRoot $compute -StageRoot $stageRoot `
        -ComputeReceiptRoot $receiptRoot -LeafReceiptRoot $leafReceiptRoot -KeepRunIds @($currentRun) -Now $now)

    $expectedRemoved = @($plainOld, $finishedSucceeded, $finishedFailed, $withJunction, $olderThanDay,
        $abandonedNoReceipt, $abandonedAccepted, $abandonedSuite)
    Assert-Test -Condition ((@($removed | Sort-Object) -join ',') -ceq (@($expectedRemoved | Sort-Object) -join ',')) `
        -Message "Prune removed [$($removed -join ', ')]; expected [$($expectedRemoved -join ', ')]."
    foreach ($runId in $expectedRemoved) {
        Assert-Test -Condition (-not (Test-Stage $runId)) -Message "Old stage $runId was not pruned."
    }
    foreach ($runId in $newest) {
        Assert-Test -Condition (Test-Stage $runId) -Message "Newest stage $runId was pruned."
    }
    Assert-Test -Condition (Test-Stage $currentRun) -Message 'The current run stage was pruned.'
    Assert-Test -Condition (Test-Stage $pendingNoReceipt) -Message 'A stage with a request and no receipt was pruned.'
    Assert-Test -Condition (Test-Stage $pendingAccepted) -Message 'A stage whose deployment is still accepted was pruned.'
    Assert-Test -Condition (Test-Stage $unreadableRequest) -Message 'A stage with an unreadable request was pruned.'
    Assert-Test -Condition (Test-Stage $pendingSuite) -Message 'A stage named by an unfinished RedLeaf suite request was pruned.'
    foreach ($runId in @($abandonedNoReceipt, $abandonedAccepted, $abandonedSuite)) {
        Assert-Test -Condition (-not (Test-Stage $runId)) -Message "A stage named only by an abandoned request ($runId) was kept."
    }
    Assert-Test -Condition (Test-Stage $freshStageOnly) -Message 'A StageOnly stage under 24 hours old was pruned.'
    Assert-Test -Condition (Test-Path -LiteralPath (Join-Path $stageRoot 'leaf-test')) `
        -Message 'A directory not named like a run id was pruned.'
    Assert-Test -Condition (Test-Path -LiteralPath (Join-Path $insideTarget 'sentinel.txt')) `
        -Message 'Pruning followed a junction inside a stage and deleted its target.'
    Assert-Test -Condition (Test-Path -LiteralPath (Join-Path $runTarget 'net9.0-windows\RedCompute.dll')) `
        -Message 'Pruning followed a redirected run directory and deleted its target.'
    Assert-Test -Condition (Test-Stage $redirectedRun) -Message 'Pruning removed a redirected run directory.'
    Assert-Test -Condition (@(Get-ChildItem -LiteralPath $receiptRoot -File).Count -eq 12) `
        -Message 'Pruning changed the receipt folder.'

    Write-Host '=== prune: newest three ==='
    Clear-Stages
    $allOld = @(1..5 | ForEach-Object { Get-TestRunId $old.AddHours($_) (100 + $_) })
    foreach ($runId in $allOld) { New-TestStage $runId | Out-Null }
    # An abandoned request does not make one of the newest three prunable.
    New-ComputeRequest $allOld[4]
    $removed = @(Invoke-RedComputeStageRetention -RepositoryRoot $compute -StageRoot $stageRoot `
        -ComputeReceiptRoot $receiptRoot -Now $now)
    Assert-Test -Condition ($removed.Count -eq 2 -and -not (Test-Stage $allOld[0]) -and -not (Test-Stage $allOld[1])) `
        -Message 'The two oldest of five old stages were not pruned.'
    foreach ($runId in $allOld[2..4]) {
        Assert-Test -Condition (Test-Stage $runId) -Message "Stage $runId among the newest three was pruned."
    }

    Write-Host '=== prune: redirected staging root ==='
    Clear-Stages
    $redirectedRoot = Join-Path $testPath 'redirected-release'
    $redirectedRunId = Get-TestRunId $old 200
    Set-TestFile (Join-Path $outside "staging\$redirectedRunId\net9.0-windows\RedCompute.dll") 'keep'
    New-Item -ItemType Directory -Path $redirectedRoot -Force | Out-Null
    New-Item -ItemType Junction -Path (Join-Path $redirectedRoot '.rebuild-staging') -Target (Join-Path $outside 'staging') | Out-Null
    $refused = $false
    try {
        Invoke-RedComputeStageRetention -RepositoryRoot $testPath -StageRoot (Join-Path $redirectedRoot '.rebuild-staging') `
            -ComputeReceiptRoot $receiptRoot -KeepNewest 0 -Now $now | Out-Null
    } catch {
        $refused = $_.Exception.Message -like '*redirected by*'
    }
    Assert-Test -Condition $refused -Message 'Pruning accepted a redirected staging root.'
    Assert-Test -Condition (Test-Path -LiteralPath (Join-Path $outside "staging\$redirectedRunId\net9.0-windows\RedCompute.dll")) `
        -Message 'Pruning deleted through a redirected staging root.'
    Remove-RedComputeTreeWithoutLinks -Path $redirectedRoot

    Write-Host '=== rebuild.ps1 prunes before staging ==='
    Clear-Stages
    $rebuildOld = Get-TestRunId $old 300
    $rebuildSuite = Get-TestRunId $pending.AddHours(1) 301
    $rebuildNewest = @(1..3 | ForEach-Object { Get-TestRunId $now.AddHours(-$_) (310 + $_) })
    foreach ($runId in @($rebuildOld, $rebuildSuite) + $rebuildNewest) { New-TestStage $runId | Out-Null }
    Write-TestJson (Join-Path $leafReceiptRoot "redleaf-rebuild-$rebuildSuite.request.json") ([ordered]@{
        runId = $rebuildSuite
        computeStageDirectory = Join-Path (Join-Path $stageRoot $rebuildSuite) 'net9.0-windows'
    })
    function dotnet { throw 'isolated build reached' }
    $currentStage = Join-Path (Join-Path $stageRoot (Get-TestRunId $now 399)) 'net9.0-windows'
    $reached = $false
    try {
        & (Join-Path $compute 'rebuild.ps1') -StageOnly -StageDirectory $currentStage
    } catch {
        if ($_.Exception.Message -ne 'isolated build reached') { throw }
        $reached = $true
    }
    Remove-Item Function:\dotnet
    Assert-Test -Condition $reached -Message 'The fixture rebuild did not reach its build.'
    Assert-Test -Condition (-not (Test-Stage $rebuildOld)) -Message 'rebuild.ps1 did not prune an old stage.'
    Assert-Test -Condition (Test-Stage $rebuildSuite) -Message 'rebuild.ps1 pruned a stage named by an unfinished suite request.'
    foreach ($runId in $rebuildNewest) {
        Assert-Test -Condition (Test-Stage $runId) -Message "rebuild.ps1 pruned newest stage $runId."
    }

    Write-Host '=== deploy-staged.ps1: success removes the promoted stage, failure keeps it ==='
    $powerShellExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    function Invoke-FixtureDeployment {
        param([Parameter(Mandatory)][string]$RunId, [switch]$FailCandidate, [switch]$TamperStage)
        Clear-Stages
        Set-TestFile (Join-Path $liveDirectory 'RedCompute.exe') 'old exe'
        Set-TestFile (Join-Path $liveDirectory 'RedCompute.dll') 'old dll'
        Set-TestFile (Join-Path $liveDirectory 'RedBamboo.AppHost.dll') 'old apphost'
        $stage = New-TestStage $RunId
        Set-TestFile (Join-Path $stage 'candidate.marker') 'new'
        $manifestPath = Join-Path $receiptRoot "redcompute-rebuild-$RunId.manifest.json"
        & ([scriptblock]::Create($fixtureHelper + "`n" + '@(Get-RedBambooTreeManifest -Directory $args[0])')) $stage |
            ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
        if ($TamperStage) { Set-TestFile (Join-Path $stage 'RedCompute.dll') 'tampered' }
        $requestPath = Join-Path $receiptRoot "redcompute-rebuild-$RunId.request.json"
        Write-TestJson $requestPath ([ordered]@{
            runId = $RunId
            startedAt = (Get-Date).ToString('o')
            leafUrl = 'http://127.0.0.1:9'
            liveDirectory = $liveDirectory
            stageDirectory = $stage
            backupDirectory = Join-Path (Join-Path $backupRoot $RunId) 'net9.0-windows'
            manifestPath = $manifestPath
            receiptPath = Join-Path $receiptRoot "redcompute-rebuild-$RunId.json"
            logPath = Join-Path $receiptRoot "redcompute-rebuild-$RunId.log"
            noKernel = $false
            noLaunch = $true
            hadComputeProcess = $false
        })
        $env:REDCOMPUTE_FIXTURE_FAIL_LIVE = if ($FailCandidate) { '1' } else { '' }
        $savedPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $output = & $powerShellExe -NoProfile -NonInteractive -ExecutionPolicy Bypass `
                -File (Join-Path $compute 'deploy-staged.ps1') -RequestPath $requestPath 2>&1
            $exitCode = $LASTEXITCODE
        } finally {
            $ErrorActionPreference = $savedPreference
            Remove-Item Env:REDCOMPUTE_FIXTURE_FAIL_LIVE -ErrorAction SilentlyContinue
        }
        $receipt = Get-Content -LiteralPath (Join-Path $receiptRoot "redcompute-rebuild-$RunId.json") -Raw | ConvertFrom-Json
        [pscustomobject]@{ ExitCode = $exitCode; Receipt = $receipt; Output = ($output | Out-String) }
    }

    $promotedRun = Get-TestRunId $now 400
    $result = Invoke-FixtureDeployment $promotedRun
    Assert-Test -Condition ($result.ExitCode -eq 0 -and $result.Receipt.state -eq 'succeeded') `
        -Message "The fixture deployment did not succeed (exit $($result.ExitCode)): $($result.Receipt.error)`n$($result.Output)"
    Assert-Test -Condition ([IO.File]::ReadAllText((Join-Path $liveDirectory 'candidate.marker')) -eq 'new') `
        -Message 'The fixture deployment did not promote its stage.'
    Assert-Test -Condition (-not (Test-Stage $promotedRun)) -Message 'A successful promotion kept its stage.'
    Assert-Test -Condition (Test-Path -LiteralPath $stageRoot) -Message 'A successful promotion removed the staging root.'

    $failedRun = Get-TestRunId $now 401
    $result = Invoke-FixtureDeployment $failedRun -FailCandidate
    Assert-Test -Condition ($result.ExitCode -eq 1 -and $result.Receipt.state -eq 'failed' -and
        $result.Receipt.rollbackSucceeded -eq $true) `
        -Message "The fixture candidate failure did not fail and roll back (exit $($result.ExitCode)): $($result.Receipt.error)"
    Assert-Test -Condition (-not (Test-Path -LiteralPath (Join-Path $liveDirectory 'candidate.marker'))) `
        -Message 'The failed fixture deployment did not restore the previous output.'
    Assert-Test -Condition (Test-Path -LiteralPath (Join-Path (Join-Path $stageRoot $failedRun) 'net9.0-windows\RedCompute.dll')) `
        -Message 'A failed promotion removed its stage.'

    $refusedRun = Get-TestRunId $now 402
    $result = Invoke-FixtureDeployment $refusedRun -TamperStage
    Assert-Test -Condition ($result.ExitCode -eq 1 -and $result.Receipt.state -eq 'failed') `
        -Message "A tampered stage was not refused (exit $($result.ExitCode))."
    Assert-Test -Condition (Test-Path -LiteralPath (Join-Path (Join-Path $stageRoot $refusedRun) 'net9.0-windows\RedCompute.dll')) `
        -Message 'A refused deployment removed its stage.'

    Write-Host 'RedCompute stage retention scratch tests passed.' -ForegroundColor Green
} finally {
    if (Test-Path -LiteralPath $testPath) {
        Remove-RedComputeTreeWithoutLinks -Path $testPath
    }
}
