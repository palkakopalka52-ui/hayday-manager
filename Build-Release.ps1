param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $VisionPackagesPath
)

$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
$destination = Join-Path $output 'HayDayManager-Windows-x64.exe'
if (Test-Path -LiteralPath $destination) { throw "Файл уже существует. Выбери другую папку. $destination" }

$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
$work = Join-Path $tempRoot ('hayday-release-' + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $work 'app'
$null = New-Item -ItemType Directory -Path $payload

try {
    & (Join-Path $PSScriptRoot 'Build.ps1')
    foreach ($name in 'HayDayManager.exe','object-vision.py','stall-mask.png','sickle-mask.png') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $payload
    }
    $templateTarget = Join-Path $payload 'vision-templates'
    $null = New-Item -ItemType Directory -Path $templateTarget
    foreach ($name in 'adIcon','field-corners','listingClose','seed','shopClose','sickle','soldBadge','wheat') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "vision-templates\$name.png") -Destination $templateTarget
    }

    if (-not $VisionPackagesPath) {
        $VisionPackagesPath = Join-Path $work 'wheel-files'
        & py -3.12 -m pip --isolated install --only-binary=:all: --no-compile --target $VisionPackagesPath `
            -r (Join-Path $PSScriptRoot 'requirements.txt')
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось подготовить OpenCV и NumPy.' }
    }
    $packages = (Resolve-Path -LiteralPath $VisionPackagesPath).Path
    $pins = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'requirements.txt') -Raw | ConvertFrom-StringData)
    $numpyVersion = $pins['numpy'].TrimStart('=')
    $opencvVersion = $pins['opencv-python-headless'].TrimStart('=')
    foreach ($name in 'cv2','numpy','numpy.libs',"numpy-$numpyVersion.dist-info","opencv_python_headless-$opencvVersion.dist-info") {
        $source = (Resolve-Path -LiteralPath (Join-Path $packages $name)).Path
        $target = Join-Path $payload "vision-packages\$name"
        Get-ChildItem -LiteralPath $source -File -Recurse | Where-Object {
            $_.FullName -notmatch '[\\/]__pycache__[\\/]' -and $_.Extension -notin '.pyc','.pyo' -and
            $_.Name -ne 'direct_url.json'
        } | ForEach-Object {
            $file = Join-Path $target $_.FullName.Substring($source.Length + 1)
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file)) | Out-Null
            Copy-Item -LiteralPath $_.FullName -Destination $file
        }
    }

    $pythonArchive = Join-Path $work 'python-embedded.zip'
    Invoke-WebRequest -UseBasicParsing -TimeoutSec 60 `
        -Uri 'https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip' -OutFile $pythonArchive
    if ((Get-FileHash -LiteralPath $pythonArchive -Algorithm MD5).Hash -ne 'FE8EF205F2E9C3BA44D0CF9954E1ABD3') {
        throw 'Контрольная сумма архива Python отличается от опубликованной Python.org.'
    }
    $python = Join-Path $payload 'runtime\python'
    Expand-Archive -LiteralPath $pythonArchive -DestinationPath $python
    & (Join-Path $python 'python.exe') -I -B -X utf8 -c 'import sys; sys.path.insert(0, sys.argv[1]); import cv2, numpy; print(cv2.__version__, numpy.__version__)' `
        (Join-Path $payload 'vision-packages')
    if ($LASTEXITCODE -ne 0) { throw 'Встроенный Python не загрузил OpenCV и NumPy.' }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = Join-Path $work 'payload.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $zip)
    $launcher = Join-Path $work 'HayDayManager-Windows-x64.exe'
    $buildArgs = @('/nologo','/langversion:5','/target:winexe','/platform:x64','/optimize+','/codepage:65001',
        "/out:$launcher", "/resource:$zip,FarmDesk.ReleasePayload", "/win32manifest:$(Join-Path $PSScriptRoot 'app.manifest')")
    foreach ($name in 'System.Windows.Forms.dll','System.IO.Compression.dll','System.IO.Compression.FileSystem.dll') {
        $buildArgs += "/reference:$(Join-Path $framework $name)"
    }
    $buildArgs += Join-Path $PSScriptRoot 'release\Launcher.cs'
    & (Join-Path $framework 'csc.exe') @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "Сборка запускаемого файла завершилась ошибкой $LASTEXITCODE." }
    [IO.Directory]::CreateDirectory($output) | Out-Null
    [IO.File]::Copy($launcher, $destination, $false)
    Get-Item -LiteralPath $destination
}
finally {
    $resolved = (Resolve-Path -LiteralPath $work).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $tempRoot -and [IO.Path]::GetFileName($resolved) -like 'hayday-release-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
