[CmdletBinding(DefaultParameterSetName = 'Package')]
param(
    [Parameter(ParameterSetName = 'Package')]
    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Leaf })]
    [string] $ModelPath = (Join-Path $PSScriptRoot '..\artifacts\release\Translator\models\Hy-MT3-7B-Q8_0.gguf'),

    [Parameter(ParameterSetName = 'Package')]
    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Container })]
    [string] $RuntimePath = (Join-Path $PSScriptRoot '..\artifacts\release\Translator\runtime\llama.cpp'),

    [Parameter(Mandatory = $true, ParameterSetName = 'Package')]
    [string] $OutputPath,

    [Parameter(Mandatory = $true, ParameterSetName = 'Local')]
    [switch] $UpdateLocal,

    [string] $ProjectPath = (Join-Path $PSScriptRoot '..\src\LocalTranslator.App\LocalTranslator.App.csproj'),
    [string] $ServiceProjectPath = (Join-Path $PSScriptRoot '..\src\LocalTranslator.Service\LocalTranslator.Service.csproj'),

    [Parameter(ParameterSetName = 'Package')]
    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Leaf })]
    [string] $LightweightModelPath = (Join-Path $PSScriptRoot '..\artifacts\release\Translator\models\Hy-MT3-1.8B-Q4_K_M.gguf'),

    [Parameter(ParameterSetName = 'Package')]
    [switch] $StandardOnly
)

$ErrorActionPreference = 'Stop'

function Install-LocalBuild([string] $Stage, [string] $Destination) {
    foreach ($name in 'Translator.exe', 'Translator.Service.exe') {
        if (-not [IO.File]::Exists((Join-Path $Stage $name))) { throw "Missing build output $name" }
        if (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($name)) -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -eq (Join-Path $Destination $name) }) {
            throw "Exit $name before updating the local release."
        }
    }

    # Only replace files supplied by dotnet. Keep local settings and extra language packs.
    foreach ($name in 'models', 'runtime', 'translator.settings.json') {
        if (Test-Path -LiteralPath (Join-Path $Stage $name)) { throw "Reserved output path $name" }
    }
    $backup = "$Stage.rollback"
    $files = Get-ChildItem -LiteralPath $Stage -File -Force -Recurse
    $installed = [Collections.Generic.Stack[string]]::new()
    try {
        foreach ($file in $files) {
            $relative = $file.FullName.Substring($Stage.Length + 1)
            $target = Join-Path $Destination $relative
            if ([IO.File]::Exists($target)) {
                $previous = Join-Path $backup $relative
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($previous)) | Out-Null
                [IO.File]::Replace($file.FullName, $target, $previous)
            } else {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
                [IO.File]::Move($file.FullName, $target)
            }
            $installed.Push($relative)
        }
    } catch {
        # Unwind in reverse order. Leave the backup intact if recovery itself fails.
        while ($installed.Count) {
            $relative = $installed.Pop()
            $target = Join-Path $Destination $relative
            $previous = Join-Path $backup $relative
            if ([IO.File]::Exists($previous)) {
                [IO.File]::Replace($previous, $target, (Join-Path $Stage $relative))
            } else {
                [IO.File]::Delete($target)
            }
        }
        if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
        throw
    }
    if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
}

$resolvedModel = (Resolve-Path -LiteralPath $ModelPath).Path
$resolvedRuntime = (Resolve-Path -LiteralPath $RuntimePath).Path
$resolvedProject = (Resolve-Path -LiteralPath $ProjectPath).Path
$resolvedServiceProject = (Resolve-Path -LiteralPath $ServiceProjectPath).Path
if ($UpdateLocal) {
    $resolvedOutput = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\artifacts\release\Translator')).Path
} else {
    $resolvedOutput = [IO.Path]::GetFullPath($OutputPath).TrimEnd('\', '/')
    if (Test-Path -LiteralPath $resolvedOutput) {
        throw "OutputPath must be a new directory; existing files and directories are left untouched: $resolvedOutput"
    }
    if ($resolvedOutput.StartsWith($resolvedRuntime.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'OutputPath must be outside the runtime directory.'
    }
}

$modelFileName = [System.IO.Path]::GetFileName($resolvedModel)
$expectedModelName = 'Hy-MT3-7B-Q8_0.gguf'
if ($modelFileName -ne $expectedModelName) {
    throw "ModelPath must point to $expectedModelName; found '$modelFileName'."
}
$resolvedLightweightModel = $null
if (-not $UpdateLocal -and -not $StandardOnly) {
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

    if ($UpdateLocal) {
        Install-LocalBuild -Stage $stagePath -Destination $resolvedOutput
        Write-Host "Local application updated in $resolvedOutput. Models and runtime unchanged."
        return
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
