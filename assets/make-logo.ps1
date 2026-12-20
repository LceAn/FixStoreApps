# ================================================================
#  Regenerate the StoreAppGuard logo from assets\LogoArt.cs (the vector data lives there).
#
#    assets\logo.svg             vector source for the web (README, store page)
#    assets\logo.png             512 px
#    StoreAppGuard\app.ico       16 / 24 / 32 / 48 / 64 / 128 / 256, the exe icon
#    StoreAppGuard\app-logo.png  256 px, embedded in the exe for the window / taskbar icon
#
#  Needs nothing but Windows itself (GDI+). Run it after changing anything in LogoArt.cs.
# ============================================================
param([int]$PngSize = 512)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$app = Join-Path $repo 'StoreAppGuard'
Add-Type -TypeDefinition (Get-Content -Raw -Encoding UTF8 (Join-Path $PSScriptRoot 'LogoArt.cs')) -ReferencedAssemblies System.Drawing
$pal = [StoreAppGuard.LogoArt]::DefaultPalette()

function Save-Png([System.Drawing.Bitmap]$bmp, [string]$path) {
    [System.IO.File]::WriteAllBytes($path, [StoreAppGuard.LogoArt]::Png($bmp))
    $n = $bmp.Width
    $bmp.Dispose()
    '  {0}  ({1} x {1})' -f $path.Substring($repo.Length + 1), $n
}

# The 16 / 24 px icons drop the handle (it would blur into a blob) and enlarge the bag; the rest is the full logo.
$small = { param($size, $k, $handle) [StoreAppGuard.LogoArt]::Render($size, $pal, [single]$k, [bool]$handle, $true) }
$sizes = @(
    @{ Size = 16;  K = 1.16; Handle = $false }, @{ Size = 24; K = 1.16; Handle = $false },
    @{ Size = 32;  K = 1.04; Handle = $true },  @{ Size = 48; K = 1.04; Handle = $true },
    @{ Size = 64;  K = 1.0;  Handle = $true },  @{ Size = 128; K = 1.0; Handle = $true },
    @{ Size = 256; K = 1.0;  Handle = $true }
)

$utf8 = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $PSScriptRoot 'logo.svg'), [StoreAppGuard.LogoArt]::Svg($pal), $utf8)
'  assets\logo.svg'
Save-Png ([StoreAppGuard.LogoArt]::Render($PngSize, $pal, 1.0, $true, $true)) (Join-Path $PSScriptRoot 'logo.png')
Save-Png ([StoreAppGuard.LogoArt]::Render(256, $pal, 1.0, $true, $true)) (Join-Path $app 'app-logo.png')

$images = New-Object 'System.Collections.Generic.List[System.Drawing.Bitmap]'
foreach ($s in $sizes) { $images.Add(( & $small $s.Size $s.K $s.Handle )) }
[StoreAppGuard.LogoArt]::WriteIco((Join-Path $app 'app.ico'), $images.ToArray())
foreach ($b in $images) { $b.Dispose() }
'  StoreAppGuard\app.ico  (16 .. 256, 7 sizes)'
