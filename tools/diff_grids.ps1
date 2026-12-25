param(
    [string]$LiveFile,
    [string]$BakFile,
    [double]$ToleranceM = 2000.0
)

function Parse-Grids($file) {
    Get-Content $file | ForEach-Object {
        $line = $_.Replace(',', '')
        $t = $line -split '\s+' | Where-Object { $_ }
        if ($t.Count -ge 12 -and $t[0] -match '^\d+$') {
            $n = $t.Count
            $nums = @()
            for ($i = $n-9; $i -le $n-7; $i++) { $nums += [double]$t[$i] }
            [pscustomobject]@{
                Id     = [int]$t[0]
                Name   = ($t[1..($n-12)] -join ' ')
                Owner  = $t[$n-11]
                Player = $t[$n-10]
                X = $nums[0]; Y = $nums[1]; Z = $nums[2]
                Blocks = [int]$t[$n-6]
                Pcu    = [int]$t[$n-5]
                Power  = $t[$n-4]
                OreDet = $t[$n-3]
                Drills = [int]$t[$n-2]
                Dist   = [int]$t[$n-1]
            }
        }
    }
}

$live = @(Parse-Grids $LiveFile)
$bak  = @(Parse-Grids $BakFile)
Write-Host ("parsed live: {0}, backup: {1}" -f $live.Count, $bak.Count)

function Dist3($a, $b) {
    $dx = $a.X - $b.X; $dy = $a.Y - $b.Y; $dz = $a.Z - $b.Z
    [math]::Sqrt($dx*$dx + $dy*$dy + $dz*$dz)
}

$usedLive = New-Object 'bool[]' $live.Count
$trulyGone = @()
$drifted = 0
foreach ($bg in $bak) {
    $best = -1; $bestD = [double]::MaxValue
    for ($i = 0; $i -lt $live.Count; $i++) {
        if ($usedLive[$i]) { continue }
        $lg = $live[$i]
        if ($lg.Name -ne $bg.Name) { continue }
        $d = Dist3 $bg $lg
        if ($d -lt $bestD) { $bestD = $d; $best = $i }
    }
    if ($best -ge 0 -and $bestD -le $ToleranceM) {
        $usedLive[$best] = $true
        if ($bestD -gt 1.0) { $drifted++ }
    } else {
        $trulyGone += $bg
    }
}

$trulyNew = @()
for ($i = 0; $i -lt $live.Count; $i++) {
    if (-not $usedLive[$i]) { $trulyNew += $live[$i] }
}

Write-Host ("matched (drifted >1m): {0}" -f $drifted)
Write-Host ("=== TRULY GONE from live save (in backup, no counterpart) : {0} ===" -f $trulyGone.Count)
$trulyGone | Sort-Object { $_.Dist } -Descending | ForEach-Object { "bakId=$($_.Id) '$($_.Name)' owner=$($_.Owner) player=$($_.Player) blocks=$($_.Blocks) pcu=$($_.Pcu) dist=$($_.Dist) pos=($($_.X),$($_.Y),$($_.Z))" }
Write-Host ("sum PCU gone: {0}" -f (($trulyGone | Measure-Object Pcu -Sum).Sum))

Write-Host ("=== TRULY NEW in live save : {0} ===" -f $trulyNew.Count)
$trulyNew | Sort-Object { $_.Dist } -Descending | ForEach-Object { "liveId=$($_.Id) '$($_.Name)' owner=$($_.Owner) player=$($_.Player) blocks=$($_.Blocks) pcu=$($_.Pcu) dist=$($_.Dist)" }

Write-Host ("=== ID mapping shifts (sample, first 15 matched pairs) ===")
$pairs = @()
foreach ($bg in $bak) {
    for ($i = 0; $i -lt $live.Count; $i++) {
        if ($live[$i].Name -eq $bg.Name -and -not $usedLive[$i]) {
            $pairs += [pscustomobject]@{ Name=$bg.Name; BakId=$bg.Id; LiveId=$live[$i].Id }
            break
        }
    }
}
$pairs | Where-Object { $_.BakId -ne $_.LiveId } | Select-Object -First 15 | ForEach-Object { "'$($_.Name)': $($_.BakId) -> $($_.LiveId)" }
$shiftCount = ($pairs | Where-Object { $_.BakId -ne $_.LiveId }).Count
Write-Host ("total shifted ids: {0} of {1} pairs" -f $shiftCount, $pairs.Count)