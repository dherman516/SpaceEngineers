# deploy.ps1 - Full clean (removes every bin\, obj\ and dist\ under the repo), then
# builds every flavor (Core library, CLI exe, GUI exe) and deploys them into one
# folder: dist\. Safe to run from anywhere.
#
#   & "C:\Users\dherm\Documents\Strata\Workspace\SE2SaveEditor\deploy.ps1"
#
# Result:
#   dist\SE2SaveEditor.exe       - command-line tool
#   dist\SE2SaveEditor.Gui.exe   - Windows Forms GUI
#   (+ shared SE2SaveEditor.Core.dll and runtime deps for both)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$sln  = Join-Path $root 'SE2SaveEditor.sln'
$dist = Join-Path $root 'dist'

Write-Host '== Cleaning previous build artifacts =='
$stale = Get-ChildItem $root -Recurse -Directory -Force |
    Where-Object {
        $_.Name -in @('bin', 'obj') -and
        $_.FullName.StartsWith($root + '\') -and
        $_.FullName -notmatch '\\(bin|obj)\\'
    }
if ($stale) {
    $stale | ForEach-Object { '  removing ' + $_.FullName }
    $stale | Remove-Item -Recurse -Force
} else {
    '  nothing to clean'
}

Write-Host '== Building solution (Core + CLI + GUI) =='
dotnet build $sln -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Solution build failed.' }

Write-Host '== Deploying to dist\ =='
if (Test-Path $dist) {
    $full = (Resolve-Path $dist).Path
    if ($full -notmatch '\\dist$') { throw "Refusing to clean unexpected path: $full" }
    Remove-Item $dist -Recurse -Force
}
dotnet publish (Join-Path $root 'SE2SaveEditor.csproj')         -c Release -o $dist --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'CLI publish failed.' }
dotnet publish (Join-Path $root 'Gui\SE2SaveEditor.Gui.csproj') -c Release -o $dist --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'GUI publish failed.' }

Write-Host '== dist\ contents =='
Get-ChildItem $dist -File | Sort-Object Name | ForEach-Object { '{0,10:N0}  {1}' -f $_.Length, $_.Name }
Write-Host ''
Write-Host 'Deploy complete.'
Write-Host '  CLI: dist\SE2SaveEditor.exe'
Write-Host '  GUI: dist\SE2SaveEditor.Gui.exe'