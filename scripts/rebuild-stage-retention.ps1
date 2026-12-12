# Bounded retention for RedCompute's isolated Release stages (.rebuild-staging\<runId>).
# rebuild.ps1 prunes old stages before it stages a new one; deploy-staged.ps1 removes the
# stage it promoted once the deployment succeeded. Windows PowerShell 5.1 compatible.
#
# A stage is removed only when every rule below lets it go:
#  - its directory is named like a run id (yyyyMMdd-HHmmss-fff-xxxxxxxx); anything else is not ours;
#  - it is not among the newest $KeepNewest run ids, and it is not the current run;
#  - no request that has not finished names it: a RedCompute request
#    (.rebuild-receipts\redcompute-rebuild-<runId>.request.json) or a RedLeaf suite request
#    (redleaf's .rebuild-receipts\redleaf-rebuild-<runId>.request.json, whose computeStageDirectory
#    lives here). A request is finished only once its receipt (<same name>.json) reads
#    state 'succeeded' or 'failed'; a missing or unreadable receipt, or an unreadable request, protects,
#    until the request's run id is older than $AbandonedAfter (7 days): a deployment that never wrote a
#    terminal receipt by then was abandoned (refused before its receipt, or a never submitted
#    -PrepareOnly), so it no longer protects. A request whose file name holds no run id protects forever;
#  - its run id is at least $MinimumAge old. -StageOnly stages (the RedLeaf suite stage, Leaf Node
#    builds) leave no RedCompute request, so nothing proves when they are consumed: the age is their guard.
# Junctions and symbolic links are never followed: a redirected staging root refuses the prune, a
# redirected run directory is left alone, and a link inside a stage is removed as a link.

$script:RedComputeStageRunIdPattern = '^\d{8}-\d{6}-\d{3}-[a-f0-9]{8}$'

function Assert-RedComputeUnredirectedPath {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$RepositoryRoot)

    # Same check as RedLeaf's Assert-LeafUnredirectedPath: no component below the checkout may be a
    # reparse point (junction or symbolic link).
    $root = [IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\')
    for ($part = [IO.Path]::GetFullPath($Path).TrimEnd('\');
         $part -and $part.TrimEnd('\').StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase);
         $part = [IO.Path]::GetDirectoryName($part)) {
        if ((Test-Path -LiteralPath $part) -and
            ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing path '$Path' redirected by '$part'."
        }
    }
}

function Remove-RedComputeTreeWithoutLinks {
    # Deletes a directory tree. A junction or symbolic link anywhere in it is removed as a link;
    # its target is never entered (Windows PowerShell 5.1's Remove-Item -Recurse can follow them).
    param([Parameter(Mandatory)][string]$Path)

    $directory = New-Object IO.DirectoryInfo $Path
    if (-not $directory.Exists) { return }
    if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        $directory.Delete()
        return
    }
    foreach ($child in $directory.GetFileSystemInfos()) {
        if ($child -is [IO.DirectoryInfo]) {
            if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                $child.Delete()
            } else {
                Remove-RedComputeTreeWithoutLinks -Path $child.FullName
            }
        } else {
            if ($child.Attributes -band [IO.FileAttributes]::ReadOnly) {
                $child.Attributes = $child.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
            }
            $child.Delete()
        }
    }
    if ($directory.Attributes -band [IO.FileAttributes]::ReadOnly) {
        $directory.Attributes = $directory.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
    }
    $directory.Delete()
}

function Get-RedComputeStageRunTime {
    param([Parameter(Mandatory)][string]$RunId)

    $parsed = [DateTime]::MinValue
    if ([DateTime]::TryParseExact($RunId.Substring(0, 19), 'yyyyMMdd-HHmmss-fff',
            [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeLocal,
            [ref]$parsed)) {
        return $parsed
    }
    return $null
}

function Test-RedComputeRequestFinished {
    param([Parameter(Mandatory)][string]$RequestPath)

    $receiptPath = $RequestPath -replace '\.request\.json$', '.json'
    if (-not (Test-Path -LiteralPath $receiptPath -PathType Leaf)) { return $false }
    try {
        $receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json
    } catch {
        return $false
    }
    return ($receipt -and ([string]$receipt.state -ceq 'succeeded' -or [string]$receipt.state -ceq 'failed'))
}

function Get-RedComputeUnfinishedStageRuns {
    # Run ids under $StageRoot named by a request that has not finished.
    param(
        [Parameter(Mandatory)][string]$StageRoot,
        [Parameter(Mandatory)][string]$ComputeReceiptRoot,
        [string]$LeafReceiptRoot,
        [TimeSpan]$AbandonedAfter = [TimeSpan]::FromDays(7),
        [DateTime]$Now = (Get-Date)
    )

    $stageRootFull = [IO.Path]::GetFullPath($StageRoot).TrimEnd('\')
    $protected = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $sources = @(
        @{ Root = $ComputeReceiptRoot; Prefix = 'redcompute'; Field = 'stageDirectory' }
    )
    if ($LeafReceiptRoot) {
        $sources += @{ Root = $LeafReceiptRoot; Prefix = 'redleaf'; Field = 'computeStageDirectory' }
    }
    foreach ($source in $sources) {
        if (-not (Test-Path -LiteralPath $source.Root -PathType Container)) { continue }
        $pattern = '^' + $source.Prefix + '-rebuild-(.+)\.request\.json$'
        foreach ($requestFile in @(Get-ChildItem -LiteralPath $source.Root -File -Force -ErrorAction Stop)) {
            if ($requestFile.Name -notmatch $pattern) { continue }
            $fileRunId = $Matches[1]
            if (Test-RedComputeRequestFinished -RequestPath $requestFile.FullName) { continue }
            if ($fileRunId -cmatch $script:RedComputeStageRunIdPattern) {
                $requestTime = Get-RedComputeStageRunTime -RunId $fileRunId
                if ($null -ne $requestTime -and ($Now - $requestTime) -gt $AbandonedAfter) { continue }
            }

            [void]$protected.Add($fileRunId)
            try {
                $request = Get-Content -LiteralPath $requestFile.FullName -Raw | ConvertFrom-Json
                $named = if ($request) { [string]$request.($source.Field) } else { '' }
            } catch {
                $named = ''
            }
            if (-not [string]::IsNullOrWhiteSpace($named)) {
                try {
                    $runDirectory = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($named).TrimEnd('\'))
                    if ($runDirectory -and
                        [string]::Equals([IO.Path]::GetDirectoryName($runDirectory), $stageRootFull,
                            [StringComparison]::OrdinalIgnoreCase)) {
                        [void]$protected.Add([IO.Path]::GetFileName($runDirectory))
                    }
                } catch {
                    # An unparsable path names nothing here; the file name's run id is protected above.
                }
            }
        }
    }
    return ,$protected
}

function Invoke-RedComputeStageRetention {
    param(
        [Parameter(Mandatory)][string]$RepositoryRoot,
        [Parameter(Mandatory)][string]$StageRoot,
        [Parameter(Mandatory)][string]$ComputeReceiptRoot,
        [string]$LeafReceiptRoot,
        [string[]]$KeepRunIds = @(),
        [int]$KeepNewest = 3,
        [TimeSpan]$MinimumAge = [TimeSpan]::FromHours(24),
        [TimeSpan]$AbandonedAfter = [TimeSpan]::FromDays(7),
        [DateTime]$Now = (Get-Date)
    )

    Assert-RedComputeUnredirectedPath -Path $StageRoot -RepositoryRoot $RepositoryRoot
    if (-not (Test-Path -LiteralPath $StageRoot -PathType Container)) { return @() }

    $keep = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($runId in $KeepRunIds) { if ($runId) { [void]$keep.Add($runId) } }
    $unfinished = Get-RedComputeUnfinishedStageRuns -StageRoot $StageRoot -AbandonedAfter $AbandonedAfter -Now $Now `
        -ComputeReceiptRoot $ComputeReceiptRoot -LeafReceiptRoot $LeafReceiptRoot

    $runs = @()
    foreach ($entry in @(Get-ChildItem -LiteralPath $StageRoot -Directory -Force -ErrorAction Stop)) {
        if ($entry.Name -cnotmatch $script:RedComputeStageRunIdPattern) { continue }
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            Write-Host "  stage retention: leaving redirected stage $($entry.Name) untouched" -ForegroundColor DarkYellow
            continue
        }
        $runs += $entry
    }
    $newestFirst = @($runs | Sort-Object -Property Name -Descending)
    $removed = @()
    for ($index = 0; $index -lt $newestFirst.Count; $index++) {
        $run = $newestFirst[$index]
        if ($index -lt $KeepNewest) { continue }
        if ($keep.Contains($run.Name) -or $unfinished.Contains($run.Name)) { continue }
        $runTime = Get-RedComputeStageRunTime -RunId $run.Name
        if ($null -eq $runTime -or ($Now - $runTime) -lt $MinimumAge) { continue }
        try {
            Remove-RedComputeTreeWithoutLinks -Path $run.FullName
            $removed += $run.Name
        } catch {
            Write-Host "  stage retention: could not remove $($run.FullName): $($_.Exception.Message)" `
                -ForegroundColor DarkYellow
        }
    }
    if ($removed.Count -gt 0) {
        Write-Host "  stage retention: removed $($removed.Count) old stage(s)" -ForegroundColor DarkGray
    }
    return $removed
}

function Remove-RedComputePromotedStage {
    # Called by deploy-staged.ps1 only after a verified, successful promotion. Removes the stage's
    # run directory (<stage root>\<runId>), nothing outside the stage root and nothing redirected.
    param(
        [Parameter(Mandatory)][string]$RepositoryRoot,
        [Parameter(Mandatory)][string]$StageRoot,
        [Parameter(Mandatory)][string]$StageDirectory
    )

    $stageRootFull = [IO.Path]::GetFullPath($StageRoot).TrimEnd('\')
    $runDirectory = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($StageDirectory).TrimEnd('\'))
    if (-not $runDirectory -or
        -not [string]::Equals([IO.Path]::GetDirectoryName($runDirectory), $stageRootFull,
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "Promoted stage '$StageDirectory' is not a run directory under $stageRootFull."
    }
    Assert-RedComputeUnredirectedPath -Path $runDirectory -RepositoryRoot $RepositoryRoot
    Remove-RedComputeTreeWithoutLinks -Path $runDirectory
}
