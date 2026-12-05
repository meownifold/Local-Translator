[CmdletBinding()]
param(
    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Leaf })]
    [string] $ModelPath = (Join-Path $PSScriptRoot '..\artifacts\model-cache\Hy-MT3-7B-Q8_0.gguf'),

    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Container })]
    [string] $RuntimePath = (Join-Path $PSScriptRoot '..\artifacts\release\Translator\runtime\llama.cpp'),

    [Parameter(Mandatory = $true)]
    [string] $OutputPath,

    [string] $ProjectPath = (Join-Path $PSScriptRoot '..\src\LocalTranslator.App\LocalTranslator.App.csproj'),
    [string] $ServiceProjectPath = (Join-Path $PSScriptRoot '..\src\LocalTranslator.Service\LocalTranslator.Service.csproj'),

    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Leaf })]
    [string] $LightweightModelPath = (Join-Path $PSScriptRoot '..\artifacts\model-cache\Hy-MT3-1.8B-Q4_K_M.gguf'),

    [switch] $StandardOnly
)

$ErrorActionPreference = 'Stop'

$resolvedModel = (Resolve-Path -LiteralPath $ModelPath).Path
$resolvedRuntime = (Resolve-Path -LiteralPath $RuntimePath).Path
$resolvedProject = (Resolve-Path -LiteralPath $ProjectPath).Path
$resolvedServiceProject = (Resolve-Path -LiteralPath $ServiceProjectPath).Path
$resolvedOutput = [System.IO.Path]::GetFullPath($OutputPath)

if (Test-Path -LiteralPath $resolvedOutput) {
    throw "OutputPath must be a new directory; existing files and directories are left untouched: $resolvedOutput"
}

$modelFileName = [System.IO.Path]::GetFileName($resolvedModel)
$expectedModelName = 'Hy-MT3-7B-Q8_0.gguf'
if ($modelFileName -ne $expectedModelName) {
    throw "ModelPath must point to $expectedModelName; found '$modelFileName'."
}
$resolvedLightweightModel = $null
if (-not $StandardOnly) {
    $resolvedLightweightModel = (Resolve-Path -LiteralPath $LightweightModelPath).Path
    $lightweightFileName = [System.IO.Path]::GetFileName($resolvedLightweightModel)
    if ($lightweightFileName -ne 'Hy-MT3-1.8B-Q4_K_M.gguf') {
        throw "LightweightModelPath must point to Hy-MT3-1.8B-Q4_K_M.gguf; found '$lightweightFileName'."
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $resolvedRuntime 'llama-server.exe') -PathType Leaf)) {
    throw "RuntimePath must contain llama-server.exe at its top level: $resolvedRuntime"
}

$resolvedParent = Split-Path -Parent $resolvedOutput
$stagePath = Join-Path $resolvedParent ('.' + (Split-Path -Leaf $resolvedOutput) + '.staging-' + [guid]::NewGuid().ToString('N'))
$modelDestination = Join-Path $stagePath "models\$expectedModelName"
$runtimeDestination = Join-Path $stagePath 'runtime\llama.cpp'

New-Item -ItemType Directory -Path $stagePath -Force | Out-Null

try {
    dotnet publish $resolvedProject -c Release -r win-x64 --self-contained true `
        -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true `
        -p:RestoreIgnoreFailedSources=true -p:PublishSingleFile=false `
        -p:PublishDir="$stagePath\"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    dotnet publish $resolvedServiceProject -c Release -r win-x64 --self-contained true `
        -p:WindowsPackageType=None -p:PublishSingleFile=false `
        -p:RestoreIgnoreFailedSources=true -p:PublishDir="$stagePath\"
    if ($LASTEXITCODE -ne 0) {
        throw "Service dotnet publish failed with exit code $LASTEXITCODE."
    }

    New-Item -ItemType Directory -Path (Split-Path -Parent $modelDestination) -Force | Out-Null
    New-Item -ItemType Directory -Path $runtimeDestination -Force | Out-Null
    Copy-Item -LiteralPath $resolvedModel -Destination $modelDestination
    if ($resolvedLightweightModel) {
        $lightweightDestination = Join-Path $stagePath 'models\Hy-MT3-1.8B-Q4_K_M.gguf'
        Copy-Item -LiteralPath $resolvedLightweightModel -Destination $lightweightDestination
        $companionLicense = Join-Path (Split-Path -Parent $resolvedLightweightModel) 'Hy-MT3-1.8B-LICENSE.txt'
        if (Test-Path -LiteralPath $companionLicense -PathType Leaf) {
            Copy-Item -LiteralPath $companionLicense -Destination (Join-Path $stagePath 'models\Hy-MT3-1.8B-LICENSE.txt')
        }
    }
    Get-ChildItem -LiteralPath $resolvedRuntime -Force | Copy-Item -Destination $runtimeDestination -Recurse -Force

    if (Test-Path -LiteralPath $resolvedOutput) {
        throw "OutputPath appeared while publishing; existing files and directories are left untouched: $resolvedOutput"
    }
    Move-Item -LiteralPath $stagePath -Destination $resolvedOutput
}
finally {
    if (Test-Path -LiteralPath $stagePath) {
        Remove-Item -LiteralPath $stagePath -Recurse -Force
    }
}

Write-Host "Portable application published to: $resolvedOutput"
Write-Host "Model copied to: $(Join-Path $resolvedOutput "models\$expectedModelName")"
if ($resolvedLightweightModel) { Write-Host "Lightweight model copied to: $(Join-Path $resolvedOutput 'models\Hy-MT3-1.8B-Q4_K_M.gguf')" }
Write-Host "Runtime copied to: $(Join-Path $resolvedOutput 'runtime\llama.cpp')"
