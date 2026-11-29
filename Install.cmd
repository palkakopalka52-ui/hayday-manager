@echo off
setlocal DisableDelayedExpansion
set "HAYDAY_SETUP_FILE=%~f0"
set "ps=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "ps=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
"%ps%" -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "$parts = [IO.File]::ReadAllText($env:HAYDAY_SETUP_FILE) -split '(?m)^:POWERSHELL\r?$'; if ($parts.Count -ne 2) { exit 1 }; & ([ScriptBlock]::Create($parts[1]))"
set "result=%errorlevel%"
if not "%result%"=="0" pause
exit /b %result%

:POWERSHELL
$ErrorActionPreference = 'Stop'
$revision = '9470dae5f32ac18823150976f02321ef07c9c56d'
$root = Join-Path $env:LOCALAPPDATA 'HayDayManager'
$exe = Join-Path $root 'HayDayManager.exe'
$work = Join-Path $root ('setup-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
$log = Join-Path $root 'install.log'

function Download($url, $path, $sha256) {
    Write-Host "Загружаю $(Split-Path -Leaf $path)"
    $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
    if (Test-Path -LiteralPath $curl) {
        & $curl --fail --location --retry 2 --output $path $url
        if ($LASTEXITCODE -ne 0) { throw "Ошибка загрузки ($LASTEXITCODE). Адрес $url" }
    } else {
        $client = New-Object Net.WebClient
        try { $client.DownloadFile($url, $path) } finally { $client.Dispose() }
    }
    if ($sha256 -and (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash -ne $sha256) {
        throw "Контрольная сумма файла $(Split-Path -Leaf $path) не совпала."
    }
}

function Run-Installer($file, $options, [switch]$elevate) {
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $file
    $start.Arguments = $options
    $start.UseShellExecute = $true
    if ($elevate) { $start.Verb = 'runas' }
    $process = [Diagnostics.Process]::Start($start)
    try {
        # Wait for the installer itself. BlueStacks can leave its player running.
        $process.WaitForExit()
        $code = $process.ExitCode
    } finally { $process.Dispose() }
    if ($code -in 3010, 1641) { throw 'Windows запросила перезагрузку. Перезагрузи ПК и снова открой Install.cmd.' }
    if ($code -ne 0) { throw "$(Split-Path -Leaf $file) завершился с кодом $code." }
}

function Find-BlueStacks {
    $dirs = foreach ($key in 'HKLM:\SOFTWARE\BlueStacks_nxt','HKLM:\SOFTWARE\WOW6432Node\BlueStacks_nxt') {
        (Get-ItemProperty -LiteralPath $key -Name InstallDir -ErrorAction SilentlyContinue).InstallDir
    }
    foreach ($dir in (@($dirs) + @("$env:ProgramFiles\BlueStacks_nxt", "${env:ProgramFiles(x86)}\BlueStacks_nxt"))) {
        if ($dir -and (Test-Path -LiteralPath (Join-Path $dir 'HD-Player.exe') -PathType Leaf)) { return $dir }
    }
}

function Test-PieProfile {
    $folders = @((Join-Path $env:ProgramData 'BlueStacks_nxt'))
    foreach ($key in 'HKLM:\SOFTWARE\BlueStacks_nxt','HKLM:\SOFTWARE\WOW6432Node\BlueStacks_nxt') {
        $data = (Get-ItemProperty -LiteralPath $key -Name DataDir -ErrorAction SilentlyContinue).DataDir
        if ($data) { $folders += $data, (Split-Path -Parent ($data.TrimEnd('\'))) }
    }
    foreach ($folder in $folders) {
        if (-not $folder) { continue }
        $config = Join-Path $folder 'bluestacks.conf'
        if ((Test-Path -LiteralPath $config -PathType Leaf) -and
            (Select-String -LiteralPath $config -Pattern '^bst\.instance\.Pie64\.' -Quiet -ErrorAction SilentlyContinue)) { return $true }
    }
    return $false
}

function Install-BlueStacks {
    $found = Find-BlueStacks
    if ($found) { Write-Host "Использую установленный BlueStacks из $found"; return }
    Write-Host 'Устанавливаю BlueStacks 5 с Android Pie 64-bit. Размер загрузки около 3,74 ГБ.'
    $name = 'BlueStacksFullInstaller_5.22.166.1003_amd64_native.exe'
    $file = Join-Path $work $name
    Download "https://ak-build.bluestacks.com/public/app-player/windows/nxt/5.22.166.1003/e0cbf0a49445273dc3c94ced970fd7d4/FullInstaller/x64/$name" $file 'DBE8B99D3D06F520865D7ADD1C8651B4841D55BEF07FB04C9F2D025263ADCAB7'
    Run-Installer $file '-s --defaultImageName Pie64 --imageToLaunch Pie64' -elevate
    $limit = (Get-Date).AddMinutes(3)
    do {
        $dir = Find-BlueStacks
        $ready = $dir -and (Test-PieProfile)
        if ($ready -or (Get-Date) -gt $limit) { break }
        Start-Sleep -Seconds 2
    } while ($true)
    if (-not $dir) { throw 'После установки BlueStacks не найден HD-Player.exe. Проверь окно BlueStacks и повтори запуск.' }
    if (-not $ready) {
        Write-Host 'BlueStacks установлен. Если Pie64 не появился в списке, нажми «Создать» и выбери Pie 64-bit.'
        return
    }
    # On a fresh install, direct the requested Pie64 instance to the game's Play listing.
    try {
        Start-Process -FilePath (Join-Path $dir 'HD-Player.exe') -ArgumentList '--instance Pie64 --cmd installApp --package com.supercell.hayday --store com.android.vending'
        Write-Host 'Запрос на установку Hay Day отправлен в Pie64. Подтверди установку в Google Play.'
    } catch { Write-Host 'Открой Play Маркет внутри Pie64 и выбери Hay Day.' }
}

function Find-Launcher {
    $ErrorActionPreference = 'Continue'
    $paths = @("$env:LOCALAPPDATA\Programs\Python\Launcher\py.exe", "$env:SystemRoot\py.exe")
    $paths += @(Get-Command py.exe -All -CommandType Application -ErrorAction SilentlyContinue | ForEach-Object Source)
    foreach ($path in ($paths | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
        & $path -3.12 -I -c 'import sys; sys.exit(0 if sys.version_info[:2]==(3,12) and sys.maxsize > 2**32 else 1)' *> $null
        if ($LASTEXITCODE -eq 0) { return $path }
    }
}

function Install-Python {
    $py = Find-Launcher
    if (-not $py) {
        Write-Host 'Устанавливаю Python 3.12 x64 и py.exe для текущего пользователя.'
        $file = Join-Path $work 'python-3.12.10-amd64.exe'
        Download 'https://www.python.org/ftp/python/3.12.10/python-3.12.10-amd64.exe' $file '67B5635E80EA51072B87941312D00EC8927C4DB9BA18938F7AD2D27B328B95FB'
        Run-Installer $file '/quiet InstallAllUsers=0 Include_launcher=1 InstallLauncherAllUsers=0 Include_pip=1 Include_test=0 Include_doc=0 PrependPath=0'
        $py = Find-Launcher
        if (-not $py) { throw 'После установки py.exe не нашёл 64-разрядный Python 3.12.' }
    }
    Write-Host "Python 3.12 x64 доступен через $py"
    return $py
}

function Install-Ocr {
    $languages = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]::AvailableRecognizerLanguages
    if ($languages.Count -gt 0) { return }
    Write-Host 'Загружаю английский язык распознавания через Центр обновления Windows.'
    foreach ($kind in 'Basic','OCR') {
        Run-Installer "$env:SystemRoot\System32\dism.exe" "/Online /Add-Capability /CapabilityName:Language.$kind~~~en-US~0.0.1.0 /NoRestart" -elevate
    }
    if (-not [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]::AvailableRecognizerLanguages.Count) {
        throw 'Язык OCR ещё не появился. Перезагрузи Windows и снова открой Install.cmd.'
    }
}

function Test-Vision($py, $folder, $requirements) {
    if (-not (Test-Path -LiteralPath $folder -PathType Container)) { return $false }
    & $py -3.12 -I (Join-Path $work 'check-vision.py') $folder $requirements | Out-Host
    return ($LASTEXITCODE -eq 0)
}

function Install-Vision($py, $requirements) {
    $target = Join-Path $root 'vision-packages'
    @'
import sys
from pathlib import Path
from importlib.metadata import distributions

folder = Path(sys.argv[1]).resolve()
sys.path.insert(0, str(folder))
installed = {d.metadata["Name"].lower(): d.version for d in distributions(path=[str(folder)])}
for line in Path(sys.argv[2]).read_text().splitlines():
    name, version = line.split("==")
    if installed.get(name.lower()) != version:
        sys.exit(1)
import cv2, numpy
assert Path(cv2.__file__).resolve().is_relative_to(folder)
assert Path(numpy.__file__).resolve().is_relative_to(folder)
image = numpy.zeros((8, 8), dtype=numpy.uint8)
assert cv2.matchTemplate(image, image, cv2.TM_SQDIFF).shape == (1, 1)
'@ | Set-Content -LiteralPath (Join-Path $work 'check-vision.py') -Encoding ASCII
    if (Test-Vision $py $target $requirements) { return }
    Write-Host 'Устанавливаю NumPy и OpenCV из пакетов для Windows x64.'
    $new = Join-Path $work 'vision-packages'
    $venv = Join-Path $work 'python-build'
    & $py -3.12 -I -m venv $venv | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось создать временное окружение Python с pip.' }
    & (Join-Path $venv 'Scripts\python.exe') -I -m pip --isolated --disable-pip-version-check install --only-binary=:all: --target $new --index-url https://pypi.org/simple -r $requirements | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'pip не смог установить библиотеки распознавания.' }
    if (-not (Test-Vision $py $new $requirements)) {
        Write-Host 'Проверяю Microsoft Visual C++ Runtime для загрузки OpenCV.'
        $file = Join-Path $work 'vc_redist.x64.exe'
        Download 'https://aka.ms/vc14/vc_redist.x64.exe' $file
        $sig = Get-AuthenticodeSignature -LiteralPath $file
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
            throw 'Не удалось подтвердить подпись Microsoft на Visual C++ Runtime.'
        }
        Run-Installer $file '/install /quiet /norestart' -elevate
        if (-not (Test-Vision $py $new $requirements)) { throw 'Проверка OpenCV завершилась ошибкой. Подробности в install.log.' }
    }
    if (Test-Path -LiteralPath $target) { [IO.Directory]::Move($target, (Join-Path $work 'old-vision')) }
    try { [IO.Directory]::Move($new, $target) } catch {
        $old = Join-Path $work 'old-vision'
        if (Test-Path -LiteralPath $old) { [IO.Directory]::Move($old, $target) }
        throw
    }
}

$lock = $null
$logging = $false
$result = 1
try {
    $os = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
    if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64' -or $os.CurrentMajorVersionNumber -lt 10) {
        throw 'Для установки нужна Windows 10 или 11 x64 на процессоре Intel или AMD.'
    }
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    [IO.Directory]::CreateDirectory($root) | Out-Null
    try { $lock = [IO.File]::Open((Join-Path $root 'setup.lock'), 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [IO.IOException] { throw 'Папка установки занята. Если установка уже открыта, дождись её завершения.' }
    Start-Transcript -LiteralPath $log -Force | Out-Null
    $logging = $true
    if (Get-Process -Name HayDayManager -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
        throw 'Закрой окно Hay Day Manager и повтори установку.'
    }
    [IO.Directory]::CreateDirectory($work) | Out-Null
    $archive = Join-Path $work 'manager.zip'
    Download "https://codeload.github.com/palkakopalka52-ui/hayday-manager/zip/$revision" $archive
    Expand-Archive -LiteralPath $archive -DestinationPath $work
    $src = Join-Path $work "hayday-manager-$revision"
    Write-Host 'Собираю менеджер встроенным компилятором Windows.'
    & (Join-Path $src 'Build.ps1')
    $py = Install-Python
    Install-Vision $py (Join-Path $src 'requirements.txt')
    Install-Ocr
    Install-BlueStacks

    foreach ($name in 'HayDayManager.exe','object-vision.py','sickle-mask.png','stall-mask.png') {
        Copy-Item -LiteralPath (Join-Path $src $name) -Destination $root -Force
    }
    # The released application starts "py.exe". Keep a classic launcher discoverable
    # beside the EXE even before Explorer refreshes PATH after a per-user install.
    if ($py -in "$env:LOCALAPPDATA\Programs\Python\Launcher\py.exe", "$env:SystemRoot\py.exe") {
        Copy-Item -LiteralPath $py -Destination (Join-Path $root 'py.exe') -Force
    } elseif (Test-Path -LiteralPath (Join-Path $root 'py.exe')) {
        Remove-Item -LiteralPath (Join-Path $root 'py.exe')
    }
    $menu = [Environment]::GetFolderPath('Programs')
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut((Join-Path $menu 'Hay Day Manager.lnk'))
    $shortcut.TargetPath = $exe
    $shortcut.WorkingDirectory = $root
    $shortcut.Save()
    Start-Process -FilePath $exe -WorkingDirectory $root
    Write-Host 'Готово. В следующий раз открой Hay Day Manager из меню Пуск.'
    $result = 0
} catch {
    Write-Host ("Ошибка установки. " + $_.Exception.Message) -ForegroundColor Red
    if ($logging) { Write-Host "Журнал: $log" }
} finally {
    if ($logging) { Stop-Transcript | Out-Null }
    if ($lock) {
        if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
        $lock.Dispose()
    }
}
exit $result
