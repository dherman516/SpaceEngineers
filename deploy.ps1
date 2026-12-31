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
$testProj = Join-Path $root 'Core.Tests\Core.Tests.csproj'
$dist = Join-Path $root 'dist'

Write-Host '== Running unit tests before build ==' -ForegroundColor Green
if (Test-Path $testProj) {
    Write-Host '  Restoring test dependencies...'
    dotnet restore $testProj >$null 2>&1
    
    Write-Host '  Building and running tests...'
    $result = dotnet test $testProj --verbosity normal --no-build --configuration Release
    if ($LASTEXITCODE -ne 0) {
        Write-Host '====================================' -ForegroundColor Red
        Write-Host '[FAILED] Tests failed. Aborting build.' -ForegroundColor Red
        Write-Host '====================================' -ForegroundColor Red
        throw 'Test run failed.'
    } else {
        Write-Host '  [PASSED] All tests passed.' -ForegroundColor Green
    }
} else {
    Write-Host '  WARNING: Test project not found, skipping test validation.' -ForegroundColor Yellow
}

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