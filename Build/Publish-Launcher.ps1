param(
    [Parameter(Mandatory = $true)][string]$Version,
    [ValidateRange(0,65534)][int]$Revision = 0,
    [switch]$SkipPackage
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ($Version -cmatch '^([0-9]+\.[0-9]+\.[0-9]+)\.(0|[1-9][0-9]{0,4})\z') {
    $number = [int]$Matches[2]
    if ($number -gt 65534 -or ($PSBoundParameters.ContainsKey('Revision') -and $Revision -ne $number)) {
        throw '版本号第四段超出范围或与 Revision 不一致。'
    }
    $Version = $Matches[1]
    $Revision = $number
}
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw '版本号格式无效。' }
if ($Revision -gt 0 -and $Version.Contains('-')) { throw '预发布版本不能带热修订号。' }
$releaseId = if ($Revision -gt 0) { "$Version+hotfix.$Revision" } else { $Version }
$publicKey = Join-Path $repoRoot 'Build\Updates\update-public.pem'
$tools = Join-Path $repoRoot 'Build\FMLauncher.UpdateTools\FMLauncher.UpdateTools.csproj'
if (-not $SkipPackage) {
    if (-not (Test-Path -LiteralPath $publicKey)) { throw '尚未生成发布公钥，请先运行 UpdateTools keygen。' }
    dotnet run --project $tools -c Release -- verify-key --public-key $publicKey
    if ($LASTEXITCODE -ne 0) { throw '发布密钥校验失败。' }
}
$output = Join-Path $repoRoot "artifacts\release\$releaseId"
$publish = Join-Path $output 'app'
if (Test-Path -LiteralPath $publish) { throw "发布输出已存在，未覆盖：$publish" }
$project = Join-Path $repoRoot 'FocusMinecraftLauncher\FocusMinecraftLauncher.csproj'
# 以单文件方式发布启动器，原生库随包内嵌、运行时自动解压。
dotnet publish $project -c Release -r win-x64 --self-contained false -p:Version=$Version -p:HotfixRevision=$Revision `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false -o $publish
if ($LASTEXITCODE -ne 0) { throw '启动器发布构建失败。' }
$info = (Get-Item -LiteralPath (Join-Path $publish 'FocusMinecraftLauncher.exe')).VersionInfo
if ($info.ProductVersion -cne $releaseId) { throw "程序版本 $($info.ProductVersion) 与签名版本 $releaseId 不匹配。" }
if (-not $SkipPackage) {
    dotnet run --project $tools -c Release -- pack --input $publish --output $output --version $releaseId
    if ($LASTEXITCODE -ne 0) { throw '签名更新包生成失败。' }
}
Write-Host "本地发布产物：$output"
