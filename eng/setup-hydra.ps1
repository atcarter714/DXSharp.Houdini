[CmdletBinding()]
param(
    [string]$HoudiniRoot,
    [string]$HoudiniVersion = $env:DXSHARP_HOUDINI_VERSION,
    [string]$PreferenceDirectory = $env:DXSHARP_HOUDINI_PREFERENCES
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'HoudiniDiscovery.ps1')

$root = Resolve-DXHoudiniRoot -Root $HoudiniRoot -Version $HoudiniVersion -RequireHDK -RequirePython
Write-Host "Qualifying Houdini $(Get-DXHoudiniVersion $root) at $root"

Write-Host '--- OpenUSD discovery and husk renderer enumeration ---'
& (Join-Path $PSScriptRoot 'probe-hydra.ps1') -HoudiniRoot $root

Write-Host '--- Native Hydra ABI report ---'
& (Join-Path $PSScriptRoot 'build.ps1') -HydraProbe -HoudiniRoot $root

& (Join-Path $PSScriptRoot 'probe-hydra.ps1') -Aov -BothAdapters -HoudiniRoot $root

$nativeDirectory = Get-DXHoudiniNativeDirectory $root
$repo = Split-Path -Parent $PSScriptRoot
$buildRoot = Join-Path $nativeDirectory 'hydra-build'
$pluginSubdirectory = 'dso/usd_plugins/DXSharp'
$buildPlugin = Join-Path $buildRoot $pluginSubdirectory
$aovLibrary = Join-Path $repo 'artifacts/hydra-probe/DXSharp.HydraProbe.dll'
$manifest = Join-Path $buildRoot 'UsdRenderers.json'
$pluginFiles = @((Join-Path $buildPlugin 'DXSharpHydra.dll'), (Join-Path $buildPlugin 'plugInfo.json'), $aovLibrary)

# Keep installed DLLs outside the build tree so a running Houdini can retain its loaded build.
$hashes = (Get-FileHash -LiteralPath ($pluginFiles + $manifest)).Hash -join ''
$buildId = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes($hashes))).Substring(0,16)
$rendererRoot = Join-Path $nativeDirectory "hydra-runtime/$buildId"
$pluginDirectory = Join-Path $rendererRoot $pluginSubdirectory
New-Item -ItemType Directory -Force -Path $pluginDirectory | Out-Null
foreach ($file in $pluginFiles) {
    $target = Join-Path $pluginDirectory (Split-Path -Leaf $file)
    if (-not (Test-Path -LiteralPath $target) -or (Get-FileHash $target).Hash -ne (Get-FileHash $file).Hash) {
        Copy-Item -LiteralPath $file -Destination $target
    }
}
Copy-Item -LiteralPath $manifest -Destination $rendererRoot

$version = Get-DXHoudiniVersion $root
$appVersion = $version.ToString(3)
$package = @{
    enable = "houdini_version == '$appVersion'"
    hpath = $rendererRoot.Replace('\','/')
    env = @(@{ PXR_PLUGINPATH_NAME = $pluginDirectory.Replace('\','/') })
} | ConvertTo-Json -Depth 4

# Exercise the same package through Houdini's loader before installing it.
$validationPreferences = Join-Path $nativeDirectory 'hydra-test/houdini__HVER__'
$validationPackages = (Join-Path $validationPreferences 'packages').Replace('__HVER__', "$($version.Major).$($version.Minor)")
$packageName = "DXSharp.Hydra.$appVersion.json"
New-Item -ItemType Directory -Force -Path $validationPackages | Out-Null
$package | Set-Content -LiteralPath (Join-Path $validationPackages $packageName) -Encoding utf8

$oldPreferences = $env:HOUDINI_USER_PREF_DIR
$oldHfs = $env:HFS
$oldPath = $env:PATH
try {
    $env:HOUDINI_USER_PREF_DIR = $validationPreferences
    $env:HFS = $root
    $env:PATH = (Join-Path $root 'bin') + ';' + $env:PATH
    $lines = @(& (Join-Path $root 'bin/husk.exe') --list-renderers 2>&1 | ForEach-Object { Write-Host $_; "$_" })
    if ($LASTEXITCODE -ne 0 -or -not ($lines -match 'DXSharpRendererPlugin.*DXSharp \(Preview\)' -and
                                     -not ($lines -match 'DXSharpRendererPlugin.*unsupported'))) {
        throw 'husk did not find a supported DXSharp renderer.'
    }
    & (Join-Path $root 'bin/hython.exe') (Join-Path $PSScriptRoot 'verify-hydra-menu.py')
    if ($LASTEXITCODE -ne 0) { throw 'DXSharp is missing from the USD Render ROP menu.' }

    $smokePath = Join-Path $nativeDirectory 'hydra-test/dxsharp-smoke.png'
    if (Test-Path -LiteralPath $smokePath) { Remove-Item -LiteralPath $smokePath }
    & (Join-Path $root 'bin/husk.exe') --renderer DXSharpRendererPlugin -f 1 -n 1 -o $smokePath (Join-Path $repo 'native/hydra/smoke.usda')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $smokePath -PathType Leaf)) {
        throw 'husk failed to render the DXSharp smoke scene.'
    }

    Add-Type -AssemblyName System.Drawing
    $image = [Drawing.Bitmap]::new($smokePath)
    try {
        if ($image.Width -ne 61 -or $image.Height -ne 47) { throw 'Unexpected DXSharp smoke image dimensions.' }
        $green = [Drawing.Color]::Lime.ToArgb()
        for ($y = 0; $y -lt $image.Height; $y++) {
            for ($x = 0; $x -lt $image.Width; $x++) {
                if ($image.GetPixel($x, $y).ToArgb() -ne $green) {
                    throw "DXSharp smoke image pixel at ($x, $y) is not opaque green."
                }
            }
        }
    }
    finally {
        $image.Dispose()
    }
    Write-Host "PASS: DXSharp rendered a 61 x 47 green frame through husk ($smokePath)."

    $meshPattern = Join-Path $nativeDirectory 'hydra-test/dxsharp-mesh.$F.png'
    $meshPaths = @(2..4 | ForEach-Object { $meshPattern.Replace('$F', "$_") })
    foreach ($meshPath in $meshPaths) {
        if (Test-Path -LiteralPath $meshPath) { Remove-Item -LiteralPath $meshPath }
    }
    & (Join-Path $root 'bin/husk.exe') --renderer DXSharpRendererPlugin -f 2 -n 3 -o $meshPattern (Join-Path $repo 'native/hydra/smoke.usda')
    if ($LASTEXITCODE -ne 0) { throw 'husk failed to render the DXSharp mesh sequence.' }
    $triangles = foreach ($meshPath in $meshPaths) {
        $image = [Drawing.Bitmap]::new($meshPath)
        try {
            $background = $image.GetPixel(0, 0).ToArgb()
            $count = $sumX = $sumY = 0
            $minRed = 255
            $maxRed = 0
            for ($y = 0; $y -lt $image.Height; $y++) {
                for ($x = 0; $x -lt $image.Width; $x++) {
                    $pixel = $image.GetPixel($x, $y)
                    if ($pixel.ToArgb() -ne $background) {
                        if ($pixel.G -ne 0 -or $pixel.B -ne 0) {
                            throw "Expected authored red displayColor in $meshPath."
                        }
                        $minRed = [Math]::Min($minRed, $pixel.R)
                        $maxRed = [Math]::Max($maxRed, $pixel.R)
                        $count++
                        $sumX += $x
                        $sumY += $y
                    }
                }
            }
            if ($count -lt 10 -or ($sumY / $count) -ge ($image.Height / 2)) {
                throw "Expected an upright triangle above the image center in $meshPath."
            }
            if ($maxRed - $minRed -lt 5) { throw "Expected interpolated face-varying color in $meshPath." }
            [pscustomobject]@{ Center = $sumX / $count; PeakRed = $maxRed }
        }
        finally {
            $image.Dispose()
        }
    }
    if ($triangles[1].Center -le $triangles[0].Center + 2 -or $triangles[2].Center -ge $triangles[1].Center - 2) {
        throw 'The triangle did not follow the expected mesh and camera movements.'
    }
    if ($triangles[0].PeakRed -le $triangles[1].PeakRed + 25) {
        throw 'Authored normal changes did not change the triangle shading.'
    }
    Write-Host 'PASS: DXSharp mesh, camera, face-varying color and authored normals through husk.'
}
finally {
    $env:HOUDINI_USER_PREF_DIR = $oldPreferences
    $env:HFS = $oldHfs
    $env:PATH = $oldPath
}

if (-not $PreferenceDirectory) { $PreferenceDirectory = $oldPreferences }
if (-not $PreferenceDirectory) {
    $PreferenceDirectory = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'houdini__HVER__'
}
$packageDirectory = Join-Path $PreferenceDirectory.Replace('__HVER__', "$($version.Major).$($version.Minor)") 'packages'
New-Item -ItemType Directory -Force -Path $packageDirectory | Out-Null
$packagePath = Join-Path $packageDirectory $packageName
$package | Set-Content -LiteralPath $packagePath -Encoding utf8
Write-Host "Installed DXSharp renderer package: $packagePath"
Write-Host 'PASS: Houdini Hydra probe qualification.'
