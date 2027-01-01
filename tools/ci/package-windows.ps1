param(
    [Parameter(Mandatory)]
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')]
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$publish = 'artifacts/installer-' + [guid]::NewGuid().ToString('N')
$out = 'artifacts/releases'
if (Test-Path $out) { throw 'Для выпуска нужен чистый каталог artifacts/releases.' }

[xml]$packages = Get-Content -LiteralPath Directory.Packages.props -Raw
$tool = ($packages.Project.ItemGroup.PackageVersion | Where-Object Include -eq 'Velopack').Version
dotnet tool install vpk --tool-path "$publish/tools" --version $tool
if ($LASTEXITCODE) { throw 'Не удалось получить упаковщик.' }

dotnet publish src/Pigeon.Desktop -c Release -r win-x64 --self-contained true -o "$publish/app" "-p:Version=$Version"
if ($LASTEXITCODE) { throw 'Ошибка сборки хоста.' }
dotnet run --project tools/Pigeon.SpriteBake -c Release -- --out "$publish/app/sprites/pigeon-black"
if ($LASTEXITCODE) { throw 'Ошибка сборки атласа.' }

& "$publish/tools/vpk.exe" pack --runtime win-x64 --packId Pigeon.Desktop --packVersion $Version --packTitle Pigeon --packDir "$publish/app" --mainExe Pigeon.Desktop.exe --outputDir $out
if ($LASTEXITCODE) { throw 'Ошибка упаковки.' }
foreach ($mask in '*Setup.exe', '*-full.nupkg', 'releases.*.json') {
    if (-not (Get-ChildItem -LiteralPath $out -Filter $mask -File)) { throw "Нет файла $mask" }
}

Get-ChildItem -LiteralPath $out -Filter '*Setup.exe' | ForEach-Object {
    $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    "$hash  $($_.Name)" | Set-Content -LiteralPath "$out/SHA256SUMS.txt" -Encoding ascii
}
Copy-Item -LiteralPath docs/install-windows.md -Destination $out
