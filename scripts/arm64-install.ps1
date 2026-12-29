param(
    [string]$StatePath,
    [string]$Dotnet = 'dotnet',
    [string]$Image = 'legacyai-integrated:arm64',
    [string]$ModelPath
)
. (Join-Path $PSScriptRoot 'arm64-common.ps1')
& (Join-Path $PSScriptRoot 'preflight.ps1') -Mode arm64 -Output text
if ($LASTEXITCODE -eq 2) { throw 'Preflight checks failed. Resolve blockers and retry.' }
if ($LASTEXITCODE -ne 0) { throw 'Preflight checks did not complete successfully.' }
& (Join-Path $PSScriptRoot 'install-cli.ps1') -CheckOnly
if (-not $StatePath) { $StatePath = Join-Path $script:ProjectRoot '.state\integrated' }
Assert-IntegratedDocker
$state = Get-IntegratedState $StatePath
$null = Get-IntegratedKey $state '.data-key' -Create
$context = Join-Path $script:ProjectRoot '.deploy\integrated-context'
New-Item -ItemType Directory -Path $context -Force | Out-Null
& $Dotnet publish (Join-Path $script:ProjectRoot 'src\LegacyAI.Service\LegacyAI.Service.csproj') -c Release -r win-arm64 --self-contained true -o (Join-Path $context 'app') -m:1 "-p:BaseOutputPath=$(Join-Path $script:ProjectRoot '.deploy\build-container\')"
Assert-NativeSuccess 'Publishing the self-contained ARM64 service'
& $Dotnet publish (Join-Path $script:ProjectRoot 'src\LegacyAI.SnapshotPublisher\LegacyAI.SnapshotPublisher.csproj') -c Release -r win-arm64 --self-contained true -o (Join-Path $script:ProjectRoot '.deploy\host-bridge') -m:1 "-p:BaseOutputPath=$(Join-Path $script:ProjectRoot '.deploy\build-bridge\')"
Assert-NativeSuccess 'Publishing the optional authorized host-access bridge'
Copy-Item -LiteralPath (Join-Path $script:ProjectRoot 'containers\Dockerfile.integrated-arm64') -Destination (Join-Path $context 'Dockerfile') -Force
$redistributable = Join-Path $context 'vc_redist.arm64.exe'
if (-not (Test-Path -LiteralPath $redistributable)) {
    Invoke-WebRequest 'https://aka.ms/vs/17/release/vc_redist.arm64.exe' -OutFile $redistributable -UseBasicParsing
}
$signature = Get-AuthenticodeSignature -LiteralPath $redistributable
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
    throw 'The ARM64 runtime installer must have a valid Microsoft Corporation signature.'
}
$target = 'final-download'
if ($ModelPath) {
    $model = (Resolve-Path -LiteralPath $ModelPath).Path
    if (-not (Test-Path -LiteralPath (Join-Path $model 'genai_config.json'))) { throw 'ModelPath must contain the official Phi CPU v5 assets and genai_config.json.' }
    $destination = Join-Path $context 'model'
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    if ($model.TrimEnd('\') -ine $destination.TrimEnd('\')) {
        Get-ChildItem -LiteralPath $model | Copy-Item -Destination $destination -Recurse -Force
    }
    & (Join-Path $context 'app\LegacyAI.Service.exe') --limit-model-context $destination
    Assert-NativeSuccess 'Configuring the cached model context'
    Copy-Item -LiteralPath (Join-Path $script:ProjectRoot 'containers\Dockerfile.integrated-cached-arm64') -Destination (Join-Path $context 'Dockerfile') -Force
    $target = ''
}
if ($target) { & docker build --isolation hyperv --memory 8g --target $target -t $Image $context }
else { & docker build --isolation hyperv --memory 8g -t $Image $context }
Assert-NativeSuccess 'Building the combined ARM64 adapter and Phi image'
$architecture = & docker image inspect $Image --format '{{.Os}}/{{.Architecture}}'
Assert-NativeSuccess 'Verifying the resulting image architecture'
if ($architecture -ne 'windows/arm64') { throw "Unexpected image architecture: $architecture" }
& (Join-Path $PSScriptRoot 'install-cli.ps1')
Write-Host "Built $Image (Windows ARM64 Server Core). The private host bridge credential is outside the image in $state; no administrator key is required."
