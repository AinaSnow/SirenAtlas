param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\Data\combat_card_sources.json'),
    [string]$ApiUrl = 'https://ffxivcollect.com/api/triad/cards'
)

$ErrorActionPreference = 'Stop'

# Known open-world direct FATE drop metadata (TerritoryTypeId & FateIds) for the 4 non-gemstone FATE drop cards.
# These 4 are the only open-world RNG FATE drop cards; Bicolor Gemstone FATE cards are classified separately as FateVendor.
$knownFateDrops = @{
    85  = @{ territoryTypeId = 398; fateIds = @(838) }             # Special Tarasque Force (The Dravanian Forelands)
    124 = @{ territoryTypeId = 400; fateIds = @(872, 873, 874) }   # End of the Rainbow / Rastaban Vibration / Mogicide (The Churning Mists)
    188 = @{ territoryTypeId = 622; fateIds = @(1267) }            # Wham, Bam, Thank You, Mammoth (The Azim Steppe)
    189 = @{ territoryTypeId = 621; fateIds = @(1277) }            # Tall Tale (The Lochs)
}

Write-Host "Fetching card catalog from $ApiUrl ..."
$response = Invoke-RestMethod -Uri $ApiUrl -TimeoutSec 45 -Headers @{ 'User-Agent' = 'SirenAtlas-Sync/0.1' }
if (-not $response -or -not $response.results) {
    throw 'Empty response from FFXIVCollect API.'
}

$entries = New-Object System.Collections.Generic.List[object]
$totalSources = 0

foreach ($card in ($response.results | Sort-Object { [int]$_.id })) {
    $cardId = [int]$card.id
    $matchedSources = New-Object System.Collections.Generic.List[object]

    foreach ($src in $card.sources) {
        $rawType = [string]$src.type
        $relatedType = [string]$src.related_type
        $relatedId = if ($null -ne $src.related_id) { [uint32]$src.related_id } else { [uint32]0 }
        $text = [string]$src.text

        $kind = $null
        $tier = 'Manual'
        $cfcId = [uint32]0
        $territoryId = [uint32]0
        $fateIds = @()

        if ($relatedType -eq 'Instance' -and $relatedId -gt 0) {
            switch ($rawType) {
                'Dungeon'     { $kind = 'Dungeon';    $tier = 'AutoDutyCandidate' }
                'Trial'       { $kind = 'Trial';      $tier = 'AutoDutyCandidate' }
                'Raid'        { $kind = 'Raid';       $tier = 'AutoDutyCandidate' }
                'V&C Dungeon' { $kind = 'Variant';    $tier = 'AutoDutyCandidate' }
                default       { $kind = 'Instance';   $tier = 'AutoDutyCandidate' }
            }
            $cfcId = $relatedId
        }
        elseif ($rawType -eq 'FATE') {
            if ($text -match 'Gemstones') {
                $kind = 'FateVendor'
                $tier = 'Manual'
            }
            else {
                $kind = 'FateDrop'
                $tier = 'FateAuto'
                if ($knownFateDrops.ContainsKey($cardId)) {
                    $territoryId = [uint32]$knownFateDrops[$cardId].territoryTypeId
                    $fateIds = @($knownFateDrops[$cardId].fateIds | ForEach-Object { [uint32]$_ })
                }
            }
        }
        elseif ($rawType -in @('Eureka', 'Bozja', 'Deep Dungeon', 'Occult Crescent')) {
            $kind = ($rawType -replace '\s+', '')
            $tier = 'ExplorationZone'
        }
        elseif ($rawType -eq 'Trial' -and $relatedId -eq 0) {
            $kind = 'TrialVendor'
            $tier = 'Manual'
        }

        if ($null -ne $kind) {
            $matchedSources.Add([ordered]@{
                kind                     = $kind
                automationTier           = $tier
                contentFinderConditionId = $cfcId
                territoryTypeId          = $territoryId
                fateIds                  = $fateIds
                textEn                   = $text
            })
            $totalSources++
        }
    }

    if ($matchedSources.Count -gt 0) {
        $entries.Add([ordered]@{
            cardId     = $cardId
            cardNameEn = [string]$card.name
            patch      = [string]$card.patch
            sources    = $matchedSources
        })
    }
}

$outputDir = Split-Path -Parent $OutputPath
if (-not (Test-Path $outputDir)) {
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
}

$payload = [ordered]@{
    schemaVersion     = 1
    source            = $ApiUrl
    generatedUtc      = [DateTime]::UtcNow.ToString('o')
    totalApiCards     = [int]$response.count
    combatCardCount   = $entries.Count
    combatSourceCount = $totalSources
    entries           = $entries
}

$json = $payload | ConvertTo-Json -Depth 8
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Resolve-Path $outputDir).Path + '\' + (Split-Path -Leaf $OutputPath), $json, $utf8NoBom)

Write-Host "Wrote $($entries.Count) cards ($totalSources combat sources) to $OutputPath"
