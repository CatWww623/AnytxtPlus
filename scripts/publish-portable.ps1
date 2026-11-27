param([string]$OutputDirectory = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root 'artifacts\public-win-x64'
}
$output = [IO.Path]::GetFullPath($OutputDirectory)
if ((Test-Path -LiteralPath $output) -and (Get-ChildItem -LiteralPath $output -Force | Select-Object -First 1)) {
    throw '请选择空输出目录，以免把旧文件混入发布包。'
}
Push-Location $root
try {
    foreach ($component in 'Host','App') {
        $project = "src\AnytxtPlus.$component\AnytxtPlus.$component.csproj"
        & dotnet restore $project -r win-x64 --locked-mode
        if ($LASTEXITCODE) { throw "还原 $component 依赖失败。" }
        & dotnet publish $project --no-restore -c Release -r win-x64 --self-contained true -o (Join-Path $output $component) '-p:DebugType=None' '-p:DebugSymbols=false' "-p:PathMap=$root=/_/src" '-p:IncludeSourceRevisionInInformationalVersion=false'
        if ($LASTEXITCODE) { throw "发布 $component 失败。" }
    }
    foreach ($name in 'LICENSE','THIRD-PARTY-NOTICES.md','licenses') {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $output -Recurse
    }
    Write-Output "完成。启动文件为 $(Join-Path $output 'App\AnytxtPlus.App.exe')"
}
finally {
    Pop-Location
}
