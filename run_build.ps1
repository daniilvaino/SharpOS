param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    # step113-followup: which CoreCLR fork build the kernel links + ships.
    # Release (default since step169) = no asserts, optimized — what runs and
    # what gets measured. Debug = _DEBUG asserts + unoptimized; needs the
    # Debug fork AND its System.Private.CoreLib built first, which a normal
    # setup does not have. Build: .\dotnet-runtime-sharpos\build_clr_sharpos.ps1 -Configuration <cfg>
    [ValidateSet("Debug", "Release")]
    [string]$ForkConfig = "Release",
    # Kernel-only build: skip CoreCLR linking + CoreClrSession compilation.
    # Resulting BOOTX64.EFI hosts no managed app — used for measuring the
    # bare kernel image size.
    [switch]$SkipCoreClr,
    # A kernel without boot-time tests (step207): no EH gates, no thread and
    # allocator stress, no smoke tests, no hosted census — straight to INIT.
    # Probes.Tests in OS/src/Kernel/Diagnostics/Probes.cs.
    [switch]$NoTests,
    # Tests without the log's extras (release 0.1): the probes run, the
    # profiler, dumps and per-step lines (Probes.Diagnostics) do not.
    [switch]$NoDiagnostics,
    # Boot the image the last run left (.qemu\esp.img) as it is: no build, no
    # staging, no new image — the files the guest wrote are still there.
    # Refused together with the switches that change what goes on the image.
    [switch]$NoBuild,
    [switch]$NoRun,
    [switch]$Stop,
    # Stage apps_native\Shell\autorun.sh as /config/autorun.sh and make INIT
    # in /config/system.env the shell with it: it runs the script and
    # the machine powers itself off. That is the unattended shape the test rig
    # needs; without the switch a build boots to the launcher as before.
    [switch]$Autorun,
    # With -Autorun: another script instead of the battery (step207) — one
    # program's check, or a script that makes files to take off the image.
    [string]$AutorunScript,
    # Trace faults instead of letting the machine die quietly. When output
    # stops mid-line and nothing follows, a triple fault and a hang look
    # exactly alike from the serial port; this tells them apart in one run.
    # Writes .qemu\qemu-debug.log (interrupts, CPU resets, guest errors) and
    # keeps QEMU alive after a reset so the log survives to be read.
    [switch]$TraceFaults,
    [int]$QmpPort = 4444,
    # Reproduce the hardware the kernel actually meets: no PS/2 controller,
    # a USB keyboard instead. Firmware still provides input pre-EBS; our own
    # post-EBS driver is PS/2-only, so the launcher goes deaf exactly as it
    # does on the test machines.
    [switch]$NoPs2,
    # Attach an xHCI controller with a keyboard and mouse, keeping PS/2 intact.
    # Target to develop the USB stack against: recent machines are usually
    # xHCI-only, while QEMU's q35 does not expose one unless asked.
    [switch]$Usb,
    # Boot with the ESP on a USB stick and no SATA disk at all — the shape of
    # the test machines, where there is no AHCI controller to fall back on.
    [switch]$UsbOnly,
    # Sound (step246): a sound card played through the host's speakers
    # (DirectSound). -AudioWav <file> instead records what it plays into a WAV,
    # for checking without anyone listening. -AudioCard: hda (Intel HD Audio,
    # ICH9 with an output codec — what machines have, step247) or ac97.
    [switch]$Audio,
    [string]$AudioWav,
    [ValidateSet("hda", "ac97")]
    [string]$AudioCard = "hda",
    # Framebuffer mode to ask the firmware for, e.g. "3840x2160".
    [string]$Resolution,
    # QEMU CPU model. qemu64 is x86-64-v1: no SSE4/AVX, so CoreLib's
    # precompiled methods that depend on them are rejected and JIT-compiled
    # instead (perf suspect 20). "max" offers everything TCG can emulate —
    # comparing the two tells how much of a benchmark that costs. +rdrand: the
    # source RandomNumberGenerator draws from (HardwareRandom); TCG emulates it.
    [string]$Cpu = "qemu64,+nx,+rdrand",
    # QEMU's accelerator: "tcg" (the default, any host) or "whpx" (Windows
    # Hypervisor Platform, step205) — timings without the emulator's own costs.
    [string]$Accel = "tcg",
    # ESP staged as a real FAT32 image. 0: 512 MiB for a kernel with tests;
    # with -NoTests sized by what goes on it — the content and a quarter
    # more, plus 64 MiB for what the system writes, in 16 MiB steps.
    [int]$EspImageSizeMb = 0,
    # Guest RAM. Past 4 GiB the firmware may load the kernel above 4 GiB, as
    # the 7 GiB laptop's did (0x1_4000_0000) — the layout that step194's
    # process slots first collided with. -MemoryMb 8192 reproduces it.
    [int]$MemoryMb = 2048,
    [string]$QemuExe,
    [string]$OvmfCode,
    [string]$OvmfVars
)

$ErrorActionPreference = "Stop"

# Force MSVC toolchain (cl.exe, link.exe) to emit messages in English
# (VSLANG=1033 = en-US). Effective only if the English MSVC language pack
# is installed; on a Russian-only install the tools fall back to localized
# (CP866) text, so the UTF-8 console setup below is what actually keeps the
# log readable.
$env:VSLANG = "1033"

# Encoding hygiene. On a localized (RU) Windows the MSVC tools write their
# output in the OEM code page (CP866); captured through the default console
# encoding and then teed to a UTF-16LE file, link/compiler errors come out
# as "каракули". Switch the whole pipeline to UTF-8: chcp 65001 makes the
# MSVC tools (which honour the console code page) emit UTF-8, PowerShell
# captures it as UTF-8, and every file write below defaults to UTF-8 too.
# Result: last_build.log is portable UTF-8 that reads cleanly everywhere.
$env:DOTNET_CLI_UI_LANGUAGE = "en"
$env:PYTHONIOENCODING = "utf-8"
try { chcp 65001 > $null } catch { }
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
    [Console]::InputEncoding  = [System.Text.Encoding]::UTF8
} catch { }   # no interactive console (redirected / CI) — chcp already covers native tools
$OutputEncoding = [System.Text.Encoding]::UTF8
$PSDefaultParameterValues['Out-File:Encoding']    = 'utf8'
$PSDefaultParameterValues['Tee-Object:Encoding']  = 'utf8'
$PSDefaultParameterValues['Set-Content:Encoding'] = 'utf8'
$PSDefaultParameterValues['Add-Content:Encoding'] = 'utf8'

if ($Stop) {
    try {
        $client = [System.Net.Sockets.TcpClient]::new()
        $client.Connect("127.0.0.1", $QmpPort)

        $stream = $client.GetStream()
        $writer = [System.IO.StreamWriter]::new($stream)
        $writer.AutoFlush = $true
        $reader = [System.IO.StreamReader]::new($stream)

        $stream.ReadTimeout = 3000
        try {
            [void]$reader.ReadLine()
        }
        catch {
        }

        $writer.WriteLine('{"execute":"qmp_capabilities"}')
        $writer.WriteLine('{"execute":"quit"}')
        Start-Sleep -Milliseconds 100

        $reader.Dispose()
        $writer.Dispose()
        $stream.Dispose()
        $client.Dispose()
        Write-Host "QEMU quit command sent to 127.0.0.1:$QmpPort."
        exit 0
    }
    catch {
        throw "Could not connect to QMP on 127.0.0.1:$QmpPort. Is QEMU running from this script?"
    }
}

function Resolve-FirstPath {
    param(
        [string[]]$Candidates,
        [string]$Label
    )

    foreach ($candidate in $Candidates) {
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            continue
        }

        $expanded = [Environment]::ExpandEnvironmentVariables($candidate)
        if (Test-Path -LiteralPath $expanded) {
            return (Resolve-Path -LiteralPath $expanded).Path
        }
    }

    throw "Could not find $Label. Pass an explicit path via the script parameter."
}

function Resolve-OptionalPath {
    param([string[]]$Candidates)

    foreach ($candidate in $Candidates) {
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            continue
        }

        $expanded = [Environment]::ExpandEnvironmentVariables($candidate)
        if (Test-Path -LiteralPath $expanded) {
            return (Resolve-Path -LiteralPath $expanded).Path
        }
    }

    return $null
}



$repoRoot = Split-Path -Parent $PSCommandPath
$efiProjectDir = Join-Path $repoRoot "OS"
$projectFile = Join-Path $efiProjectDir "OS.csproj"

if ($NoBuild) {
    # These decide what is on the image; with nothing built they would be
    # ignored, and a run that looks like "-NoTests" would boot the old kernel.
    $conflicting = @()
    if ($Autorun) { $conflicting += "-Autorun" }
    if ($AutorunScript) { $conflicting += "-AutorunScript" }
    if ($NoTests) { $conflicting += "-NoTests" }
    if ($NoDiagnostics) { $conflicting += "-NoDiagnostics" }
    if ($SkipCoreClr) { $conflicting += "-SkipCoreClr" }
    if ($NoRun) { $conflicting += "-NoRun" }
    if ($conflicting.Count -gt 0) {
        throw "-NoBuild boots the image as it is; $($conflicting -join ', ') would change it — build without -NoBuild"
    }
    $previousImage = Join-Path (Join-Path $efiProjectDir ".qemu") "esp.img"
    if (-not (Test-Path -LiteralPath $previousImage)) {
        throw "-NoBuild: no image to boot at $previousImage — build once without it"
    }
}
if (-not (Test-Path -LiteralPath $projectFile)) {
    throw "Project file not found: $projectFile"
}

[xml]$projectXml = Get-Content -LiteralPath $projectFile
$targetFramework = $null
if ($projectXml -and $projectXml.Project -and $projectXml.Project.PropertyGroup) {
    foreach ($propertyGroup in $projectXml.Project.PropertyGroup) {
        if ($propertyGroup.TargetFramework) {
            $targetFramework = $propertyGroup.TargetFramework.Trim()
            if (-not [string]::IsNullOrWhiteSpace($targetFramework)) {
                break
            }
        }
    }
}

if ([string]::IsNullOrWhiteSpace($targetFramework)) {
    throw "Could not resolve TargetFramework from $projectFile"
}

# QEMU и прошивка нужны только для запуска: с -NoRun образ собирается и там,
# где QEMU не установлен (например, машина сборки без эмулятора).
$qemuWorkDir = Join-Path $efiProjectDir ".qemu"
$localOvmfVars = $null
if (-not $NoRun) {
    if (-not $QemuExe) {
        # На Windows бинарь зовётся с .exe, на macOS и Linux — без. Порядок
        # важен под WSL: там в PATH видны и программы Windows, а windows-овский
        # QEMU не может открыть esp.img на диске WSL (block.c: assertion failed:
        # is_power_of_2(bs->bl.request_alignment)).
        $names = if ($env:OS -eq 'Windows_NT') { @("qemu-system-x86_64.exe", "qemu-system-x86_64") }
                 else { @("qemu-system-x86_64") }
        foreach ($candidate in $names) {
            $cmd = Get-Command $candidate -ErrorAction SilentlyContinue
            if ($cmd) { $QemuExe = $cmd.Source; break }
        }
    }

    $QemuExe = Resolve-FirstPath -Candidates @(
        $QemuExe,
        "C:\msys64\mingw64\bin\qemu-system-x86_64.exe",
        "C:\Program Files\qemu\qemu-system-x86_64.exe",
        "C:\Program Files\QEMU\qemu-system-x86_64.exe",
        "/opt/homebrew/bin/qemu-system-x86_64",
        "/usr/local/bin/qemu-system-x86_64",
        "/usr/bin/qemu-system-x86_64"
    ) -Label "qemu-system-x86_64"

    # Прошивка рядом с самим QEMU: <префикс>/share/qemu/edk2-*.fd. Список ниже —
    # фиксированные раскладки (Homebrew, FHS), а на NixOS префикс — путь в
    # /nix/store, узнать его можно только от бинаря; PATH-запись в профиле —
    # цепочка символических ссылок, поэтому разрешаем её до конца.
    $qemuShare = $null
    if ($QemuExe -and (Test-Path -LiteralPath $QemuExe)) {
        try {
            $qemuReal = (Get-Item -LiteralPath $QemuExe).ResolveLinkTarget($true)
            if (-not $qemuReal) { $qemuReal = Get-Item -LiteralPath $QemuExe }
            $qemuShare = Join-Path (Split-Path -Parent (Split-Path -Parent $qemuReal.FullName)) "share/qemu"
        } catch { $qemuShare = $null }
    }

    # Strict-NX OVMF (built via .\ovmf\build.ps1) is preferred.
    # Falls back to the system QEMU OVMF if not yet built.
    $OvmfCode = Resolve-FirstPath -Candidates @(
        $OvmfCode,
        (Join-Path $repoRoot "ovmf\OVMF_CODE.strict-nx.fd"),
        $(if ($qemuShare) { Join-Path $qemuShare "edk2-x86_64-code.fd" }),
        "C:\msys64\mingw64\share\qemu\edk2-x86_64-code.fd",
        "C:\Program Files\qemu\share\edk2-x86_64-code.fd",
        "C:\Program Files\QEMU\share\edk2-x86_64-code.fd",
        "C:\Program Files\qemu\share\ovmf\OVMF_CODE.fd",
        "C:\Program Files\QEMU\share\ovmf\OVMF_CODE.fd",
        "/opt/homebrew/share/qemu/edk2-x86_64-code.fd",
        "/usr/local/share/qemu/edk2-x86_64-code.fd",
        "/usr/share/qemu/edk2-x86_64-code.fd",
        "/usr/share/OVMF/OVMF_CODE_4M.fd",
        "/usr/share/OVMF/OVMF_CODE.fd"
    ) -Label "OVMF firmware code file"

    $OvmfVars = Resolve-OptionalPath -Candidates @(
        $OvmfVars,
        (Join-Path $repoRoot "ovmf\OVMF_VARS.strict-nx.fd"),
        $(if ($qemuShare) { Join-Path $qemuShare "edk2-i386-vars.fd" }),
        "C:\msys64\mingw64\share\qemu\edk2-x86_64-vars.fd",
        "C:\msys64\mingw64\share\qemu\edk2-i386-vars.fd",
        "C:\Program Files\qemu\share\edk2-x86_64-vars.fd",
        "C:\Program Files\QEMU\share\edk2-x86_64-vars.fd",
        "C:\Program Files\qemu\share\ovmf\OVMF_VARS.fd",
        "C:\Program Files\QEMU\share\ovmf\OVMF_VARS.fd",
        "/opt/homebrew/share/qemu/edk2-i386-vars.fd",
        "/usr/local/share/qemu/edk2-i386-vars.fd",
        "/usr/share/qemu/edk2-i386-vars.fd",
        "/usr/share/OVMF/OVMF_VARS_4M.fd",
        "/usr/share/OVMF/OVMF_VARS.fd"
    )

    $firmwareDir = Join-Path $qemuWorkDir "firmware"
    New-Item -ItemType Directory -Force -Path $firmwareDir | Out-Null
    $localOvmfCode = Join-Path $firmwareDir "OVMF_CODE.fd"
    Copy-Item -LiteralPath $OvmfCode -Destination $localOvmfCode -Force
    $localOvmfVars = $null
    if ($OvmfVars) {
        $localOvmfVars = Join-Path $firmwareDir "OVMF_VARS.fd"
        Copy-Item -LiteralPath $OvmfVars -Destination $localOvmfVars -Force

        # OVMF_VARS is an NVRAM store and QEMU must open the local copy for writing.
        # On NixOS the source lives in /nix/store and is read-only, so Copy-Item
        # preserves a mode that QEMU cannot write. Make only the copied VARS file
        # writable; OVMF_CODE remains read-only as intended.
        if ($env:OS -eq 'Windows_NT') {
            (Get-Item -LiteralPath $localOvmfVars).IsReadOnly = $false
        }
        else {
            & chmod u+w $localOvmfVars
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to make OVMF_VARS writable: $localOvmfVars"
            }
        }
    }
}

# Сборочные инструменты: версии из toolchain.json, проверка до начала сборки.
# Чистому ядру (-SkipCoreClr) нужны только SDK и lld-link; ядру с форком ещё
# библиотеки MSVC CRT и Windows SDK (splat xwin).
#
# -NoBuild skips from here to the launch: the build, the staging of the ESP
# tree and the image (the closing brace is at "Prepared EFI image").
if ($NoBuild) {
    Write-Host "NoBuild set: booting the previous image as it is."
}
else {
. (Join-Path $repoRoot "tools\Toolchain.ps1")
$toolchainParts = if ($SkipCoreClr) { @('lld', 'dotnet') } else { @('lld', 'winsdk', 'dotnet') }
$toolchainSaved = Enter-SharpOsToolchain -Components $toolchainParts

$env:DOTNET_CLI_HOME = Join-Path $repoRoot ".dotnet-home"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
New-Item -ItemType Directory -Force -Path $env:DOTNET_CLI_HOME | Out-Null

# Compose BuildId: <git-short-sha>[+dirty][-<tag-from-build-tag.txt>]. Shared
# with build.ps1 so the kernel and the apps in one image name the same state --
# see tools/BuildId.ps1 for why "+dirty" is there. The value is passed into
# dotnet publish as /p:BuildId=..., which OS.csproj turns into a generated
# BuildInfo.g.cs.
. (Join-Path $repoRoot "tools/BuildId.ps1")
$buildId = Get-SharpOsBuildId -RepoRoot $repoRoot

# CoffStub.Generator hosts an MSBuild task that OS.csproj imports through a
# .targets file rather than a ProjectReference, so — unlike BootAsm.Generator —
# nothing builds it implicitly. On a fresh clone the publish below fails with
# MSB4062 ("BootAsm.EmitCoffStubsTask could not be loaded"). Build it first;
# the step is incremental and costs nothing once it is up to date.
$coffStubProj = Join-Path $repoRoot "generators\CoffStub.Generator\CoffStub.Generator.csproj"
if (Test-Path -LiteralPath $coffStubProj) {
    Write-Host "Building CoffStub.Generator (MSBuild task host)..."
    # Output captured, not discarded: a bare exit code says nothing, and a
    # failure here is usually a file lock (a parallel build) whose message
    # names the file. Shown only on failure so a good build stays quiet. The
    # lock every build used to hit — the MSBuild node holding the task DLL —
    # is gone since the task runs in a task host (step238).
    $coffStubLog = & dotnet build $coffStubProj -c Release --nologo -v quiet 2>&1
    if ($LASTEXITCODE -ne 0) {
        $coffStubLog | ForEach-Object { Write-Output $_ }
        throw "CoffStub.Generator build failed with exit code $LASTEXITCODE"
    }
}

Write-Host "Building OS ($Configuration, BuildId=$buildId)..."
Push-Location $efiProjectDir
try {
    $skipArg = if ($SkipCoreClr) { "/p:SkipCoreClr=true" } else { "" }
    $testsArg = if ($NoTests) { "/p:NoTests=true" } else { "/p:NoTests=false" }
    $diagArg = if ($NoDiagnostics) { "/p:NoDiagnostics=true" } else { "/p:NoDiagnostics=false" }
    & dotnet publish $projectFile -c $Configuration -r win-x64 "/p:BuildId=$buildId" "/p:CoreClrForkConfig=$ForkConfig" $skipArg $testsArg $diagArg
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }
}
finally {
    Pop-Location
    Exit-SharpOsToolchain $toolchainSaved
}

$publishDir = Join-Path $efiProjectDir "bin\$Configuration\$targetFramework\win-x64\publish"
$builtEfi = Join-Path $publishDir "OS.exe"
if (-not (Test-Path -LiteralPath $builtEfi)) {
    $builtEfi = Get-ChildItem -LiteralPath $publishDir -Filter *.exe -File -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $builtEfi -or -not (Test-Path -LiteralPath $builtEfi)) {
    throw "Built EFI binary not found in: $publishDir"
}

$espBootDir = Join-Path $qemuWorkDir "esp\EFI\BOOT"
New-Item -ItemType Directory -Force -Path $espBootDir | Out-Null

# The volume's layout (step207). /EFI/BOOT is where UEFI looks for
# BOOTX64.EFI and nothing else belongs there; the rest:
#   /bin     programs        /tests   the battery and its data
#   /games   games and data  /config  system.env, the battery script
#   /home    the working directory to start in
#   /system  for the system beyond the kernel — empty for now
#   /sharpos the kernel's boot log and write probe; the hosted runtime
#            (CoreCLR) unless -SkipCoreClr
# Where each app goes is its .csproj's <SharpOsCategory> (tools/Apps.ps1).
# \apps, where everything lay before, is removed: an old copy there would be
# found by nothing and fill the volume.
$espRoot = Join-Path $qemuWorkDir "esp"
$legacyApps = Join-Path $espRoot "apps"
if (Test-Path -LiteralPath $legacyApps) { Remove-Item -LiteralPath $legacyApps -Recurse -Force }
$espDirs = @{}
foreach ($dir in @('bin', 'tests', 'games', 'config', 'home', 'system')) {
    $espDirs[$dir] = Join-Path $espRoot $dir
    New-Item -ItemType Directory -Force -Path $espDirs[$dir] | Out-Null
}
$bootx64 = Join-Path $espBootDir "BOOTX64.EFI"
Copy-Item -LiteralPath $builtEfi -Destination $bootx64 -Force

$espSharpOSDir = Join-Path $qemuWorkDir "esp\sharpos"
New-Item -ItemType Directory -Force -Path $espSharpOSDir | Out-Null
# The boot log (\sharpos\bootlog.txt) is the kernel's to make: it opens the
# file anew at each boot and grows it as it writes (step238). Nothing is
# staged; one left from an older build would only be cut by the next boot.
$bootLog = Join-Path $espSharpOSDir "bootlog.txt"
if (Test-Path -LiteralPath $bootLog) { Remove-Item -LiteralPath $bootLog -Force }

# Target for the filesystem write probe: a file of known size and content
# that the kernel overwrites in place. Staged fresh every run so a previous
# run's pattern cannot be mistaken for a successful write.
# Only for a kernel with tests: the probe is one of them.
$fsWriteProbe = Join-Path $espSharpOSDir "fswrite.bin"
if ($NoTests) {
    if (Test-Path -LiteralPath $fsWriteProbe) { Remove-Item -LiteralPath $fsWriteProbe -Force }
}
else {
    [System.IO.File]::WriteAllBytes($fsWriteProbe, ([byte[]]@(65) * 512))
    Write-Host "Prepared FS write probe: fswrite.bin (512 x 'A')"
}

# The license texts of the code in the image, one file per component (step229):
# MIT, BSD, Apache and MS-PL ask for them beside a binary, not only beside the
# sources. The list follows sbom.cdx.json; a source missing (a submodule not
# checked out) is said, not fatal.
$licenceDir = Join-Path $espSharpOSDir "licence"
if (Test-Path -LiteralPath $licenceDir) { Remove-Item -LiteralPath $licenceDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $licenceDir | Out-Null
$licences = [ordered]@{
    'SharpOS.txt'                       = 'LICENSE'
    'dotnet-runtime.txt'                = 'std-no-runtime\LICENSE-dotnet-runtime.TXT'
    'dotnet-runtime-notices.txt'        = 'std-no-runtime\THIRD-PARTY-NOTICES-dotnet-runtime.TXT'
    'referencesource.txt'               = 'std-no-runtime\Security\Cryptography\LICENSE-referencesource.txt'
    'SharpCompress.txt'                 = 'vendor\SharpCompress\LICENSE.txt'
    'SharpCompress-DotNetZip-MS-PL.txt' = 'vendor\SharpCompress\LICENSE-MS-PL.txt'
    'Iced.txt'                          = 'vendor\Iced\LICENSE.txt'
    'PeNet.txt'                         = 'vendor\PeNet\LICENSE'
    'TurboXml.txt'                      = 'vendor\TurboXml\LICENSE'
    'Terminal.Gui.txt'                  = 'vendor\Terminal.Gui\LICENSE'
    'Terminal.Gui.Editor.txt'           = 'vendor\TuiEditor\LICENSE'
    'AvaloniaEdit.txt'                  = 'vendor\TuiEditor\LICENSE-AvaloniaEdit.txt'
    'XtermSharp.txt'                    = 'vendor\XtermSharp\LICENSE'
    'ReadLine.txt'                      = 'vendor\ReadLine\LICENSE'
    'Meziantou.Shell.txt'               = 'vendor\Meziantou.Shell\LICENSE'
    'Kusto.Language.txt'                = 'vendor\KustoLanguage\LICENSE'
    'BabyKusto.txt'                     = 'vendor\BabyKusto\LICENSE'
    't-digest.txt'                      = 'vendor\BabyKusto\tdigest\LICENSE'
    'Lua-CSharp.txt'                    = 'vendor\LuaCSharp\LICENSE'
    'Okojo.txt'                         = 'vendor\Okojo\LICENSE'
    'Okojo-notices.md'                  = 'vendor\Okojo\THIRD_PARTY_NOTICES.md'
    'json2dir.txt'                      = 'vendor\json2dir\LICENSE'
    'SharpLibm.txt'                     = 'SharpLibm\LICENSE'
    'SharpLibm-notices.md'              = 'SharpLibm\THIRD-PARTY-NOTICES.md'
    'MOOS.txt'                          = 'OS\src\Hal\LICENSE-MOOS.txt'
    'font8x8.txt'                       = 'OS\src\Hal\LICENSE-font8x8.txt'
    'ManagedDoom-GPL-2.0.txt'           = 'apps_native\GPL_AHEAD_WARNING_DOOM_managed\licenses\LICENSE_ManagedDoom.txt'
    'FLUID-endoh1-CC-BY-SA-4.0.txt'     = 'apps_native\CC_BY_SA_AHEAD_WARNING_FLUID\LICENSE'
    'TriCNES.txt'                       = 'apps_native\TriCNES\TriCNES\LICENSE'
    'Fami.txt'                          = 'apps_native\Fami\Fami\LICENSE'
    'AccuracyCoin.txt'                  = 'vendor\AccuracyCoin\LICENSE'
    'Famidash.txt'                      = 'vendor\FamiDash\LICENSE'
    'SerenityOS-HDA.txt'                = 'OS\src\Hal\Audio\Hda\LICENSE-SerenityOS.txt'
    'MeltySynth.txt'                    = 'vendor\MeltySynth\LICENSE.txt'
    'TimGM6mb-GPL-2.0.txt'              = 'vendor\TimGM6mb\LICENSE'
}
$licenceCount = 0
foreach ($entry in $licences.GetEnumerator()) {
    $source = Join-Path $repoRoot $entry.Value
    if (Test-Path -LiteralPath $source) {
        Copy-Item -LiteralPath $source -Destination (Join-Path $licenceDir $entry.Key) -Force
        $licenceCount++
    }
    else {
        Write-Warning "licence: $($entry.Value) not found - $($entry.Key) is not in the image"
    }
}
Write-Host "Prepared licence texts: \sharpos\licence\ ($licenceCount of $($licences.Count))"

# The rest of \sharpos is the hosted runtime (CoreCLR), staged below.
# A kernel without CoreCLR (-SkipCoreClr) runs none of it, so \sharpos keeps
# only the kernel's own files, and what an earlier full build left there goes.
if ($SkipCoreClr) {
    $kernelFiles = @('fswrite.bin', 'licence')
    Get-ChildItem -LiteralPath $espSharpOSDir -Force |
        Where-Object { $_.Name -notin $kernelFiles } |
        Remove-Item -Recurse -Force
    Write-Host "SkipCoreClr: \sharpos\ holds only fswrite.bin and licence\ (the kernel makes bootlog.txt)"
}
else {
    # CoreCLR expects System.Private.CoreLib.dll at path \sharpos\System.Private.CoreLib.dll
    # (our Path.GetFullPath prepends "\sharpos\" to relative paths). Place the DLL there
    # on the EFI partition so CreateFileW -> SharpOSHost_FileOpen -> Platform.TryReadFile
    # via UEFI SimpleFileSystem can find it.
    $spcDll = Join-Path (Join-Path $repoRoot "dotnet-runtime-sharpos\artifacts\bin\coreclr\windows.x64.$ForkConfig") "System.Private.CoreLib.dll"
    if (Test-Path -LiteralPath $spcDll) {
        Copy-Item -LiteralPath $spcDll -Destination (Join-Path $espSharpOSDir "System.Private.CoreLib.dll") -Force
        Write-Host "Prepared CoreCLR BCL: \sharpos\System.Private.CoreLib.dll"
    }
    else {
        Write-Warning "System.Private.CoreLib.dll not found at $spcDll - CoreCLR init will fail with FILE_NOT_FOUND"
    }
    # Create directories that SharpOSHost_GetSystemString reports as existing.
    # GetTempPath → "C:\sharpos\tmp\", GetSystemDirectory → "C:\sharpos\system32".
    # PS FileSystemProvider validates these at PSDrive auto-mount; if a path is
    # reported but missing on disk, the entire PSDrive init throws and C: never
    # registers → all subsequent module discovery dies (no PSDrive to resolve
    # $PSHome\Modules against).
    New-Item -ItemType Directory -Force -Path (Join-Path $espSharpOSDir "tmp")      | Out-Null
    New-Item -ItemType Directory -Force -Path (Join-Path $espSharpOSDir "system32") | Out-Null
    Write-Host "Prepared empty dirs: \sharpos\tmp\ \sharpos\system32\"

    # PSReadLine reads its saved history on the first Up-arrow. The file is created
    # on demand by a normal host, but we have no writable filesystem yet, so stage an
    # empty one: a missing file makes every history navigation re-probe the path.
    $psrlHistoryDir  = Join-Path $espSharpOSDir "Microsoft\Windows\PowerShell\PSReadLine"
    $psrlHistoryFile = Join-Path $psrlHistoryDir "ConsoleHost_history.txt"
    New-Item -ItemType Directory -Force -Path $psrlHistoryDir | Out-Null
    if (-not (Test-Path -LiteralPath $psrlHistoryFile)) {
        New-Item -ItemType File -Path $psrlHistoryFile | Out-Null
    }
    Write-Host "Prepared PSReadLine history: \sharpos\Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt"

    # ...and tell PSReadLine not to write it back. The media is read-only, so every
    # accepted command otherwise ends in "Access to the path ... is denied" printed
    # in red. $PSHome\profile.ps1 is the all-hosts profile; it is already probed at
    # startup. Guarded, because a throwing profile would break the prompt itself.
    $espProfile = Join-Path $espSharpOSDir "pwsh\profile.ps1"
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $espProfile) | Out-Null
    # Written byte-exact: CRLF (the guest is Windows-shaped) and UTF-8 without BOM.
    # Set-Content would end the file with the build host's newline, and its UTF8
    # means "with BOM" in Windows PowerShell 5.1 but not in pwsh 7 — the image
    # must not depend on which host or shell built it.
    $profileText = @(
        '# SharpOS: the boot media is read-only, so history cannot be persisted.'
        '# Keep in-session history (Up-arrow still works) but never touch the file.'
        'try { Set-PSReadLineOption -HistorySaveStyle SaveNothing -ErrorAction Stop } catch { }'
        ''
    ) -join "`r`n"
    [System.IO.File]::WriteAllText($espProfile, $profileText, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "Prepared PS profile: \sharpos\pwsh\profile.ps1 (history SaveNothing)"

    # Stock PowerShell module manifests: required for built-in cmdlet registration.
    # Microsoft.PowerShell.Utility (Write-Output etc.), Microsoft.PowerShell.Management
    # (Get-ChildItem etc.), Microsoft.PowerShell.Security/Diagnostics — all import via
    # Modules/<Name>/<Name>.psd1 at PS startup. Without these manifests every cmdlet
    # lookup ends in "is not recognized" — even though the .dll is in TPA.
    # Дистрибутив PowerShell для гостя скачивается отдельно, по README:
    #   curl -L -o pwsh.zip .../PowerShell-7.6.5-win-x64.zip
    #   Expand-Archive pwsh.zip -DestinationPath payloads\pwsh\PowerShell-7.6.5-win-x64
    # Он и есть источник модулей: гость исполняет win-x64, и версия модулей должна
    # совпадать с версией сборок, которые лягут рядом (см. раскладку ниже — там
    # объяснено, почему версия дистрибутива вообще важна). Брать модули у pwsh,
    # установленного на машине сборки, нельзя: вне Windows это вообще чужая
    # платформа, а на Windows — другая версия, чем в payloads.
    # Версия — из toolchain.json (pwsh.version), каталог — ровно под неё. Раньше
    # брался «самый большой по алфавиту», и 7.10 проиграл бы 7.6.
    $pwshVersion = (Get-SharpOsToolchainSpec).pwsh.version
    $pwshDist = Get-Item -LiteralPath (Join-Path $repoRoot "payloads\pwsh\PowerShell-$pwshVersion-win-x64") -ErrorAction SilentlyContinue
    if (-not $pwshDist) {
        $others = (Get-ChildItem -LiteralPath (Join-Path $repoRoot "payloads\pwsh") -Directory -ErrorAction SilentlyContinue | ForEach-Object Name) -join ', '
        Write-Warning "payloads\pwsh\PowerShell-$pwshVersion-win-x64 нет (версия из toolchain.json)$(if ($others) { "; есть: $others" })"
    }
    $stockPwshModules = if ($pwshDist) { Join-Path $pwshDist.FullName "Modules" } else { $null }
    $espPwshModules   = Join-Path $espSharpOSDir "pwsh\Modules"
    if ($stockPwshModules -and (Test-Path -LiteralPath $stockPwshModules)) {
        New-Item -ItemType Directory -Force -Path $espPwshModules | Out-Null
        Copy-Item -LiteralPath $stockPwshModules -Destination (Join-Path $espSharpOSDir "pwsh") -Recurse -Force
        $modCount = (Get-ChildItem -LiteralPath $espPwshModules -Directory).Count
        Write-Host "Prepared pwsh modules: \sharpos\pwsh\Modules\ ($modCount modules)"
    }
    else {
        Write-Warning "Stock PowerShell Modules dir not found at $stockPwshModules - cmdlets will not register"
    }

    # Stage A — byte-for-byte NORMAL dotnet program hosting.
    #
    # A genuinely-normal `dotnet build` console app (no -nostdlib, no -r:forkSPC)
    # references System.Runtime + System.Console v10.0.0.0. The fork's full
    # Microsoft.NETCore.App (coreclr-pack/Debug/net10.0) is also v10.0.0.0 — exact
    # version match, so the SAME binary that runs via `dotnet`/`corerun` on Windows
    # binds & runs in SharpOS. We are our own hostfxr/hostpolicy: ship the fx set,
    # generate the TPA list, host via coreclr_execute_assembly.
    #
    #   \sharpos\System.Private.CoreLib.dll  — proven SPC (windows.x64.Debug)
    #   \sharpos\fx\*.dll                    — rest of framework (171, ex-SPC)
    #   \sharpos\NormalHello.dll             — stock dotnet build artifact
    #   \sharpos\tpa.txt                     — newline/semicolon TPA list (host reads)
    # step125: Use the Windows-built BCL assemblies from the fork's
    # crossgen2_publish directory. These are the same BCL DLLs as in
    # coreclr-pack/linux-x64 BUT compiled `-os windows`, so Win32-targeted
    # types (Microsoft.Win32.Registry, System.Net.Sockets, etc.) contain
    # real implementations that talk to our advapi32/ws2_32/etc. stubs
    # instead of PNSE throw bodies.
    $forkFxWinSrc = Join-Path $repoRoot "dotnet-runtime-sharpos\artifacts\bin\crossgen2_publish\x64\Release"
    $fxDest   = Join-Path $espSharpOSDir "fx"
    $normalProj = Join-Path $repoRoot "apps_managed\normal-hello"
    $normalDllSrc = Join-Path $normalProj "bin\Release\net10.0\NormalHello.dll"
    # step128 — PowerShell bootstrap shim. A managed wrapper that reflection-
    # sets SystemPolicy.s_systemLockdownPolicy = None before invoking
    # ManagedPSEntry.Main(). Lets PS 7.5 run in FullLanguage mode on bare
    # metal (CLM detection in PS 7.5 has no env-var override). See
    # apps_managed/PowerShellBootstrap/Program.cs for the override logic.
    $psBootstrapProj   = Join-Path $repoRoot "apps_managed\PowerShellBootstrap"
    $psBootstrapDllSrc = Join-Path $psBootstrapProj "bin\Release\net10.0\PowerShellBootstrap.dll"
    # Список имён — ФИЛЬТР, а не источник байтов: он нужен, чтобы из crossgen2_publish
    # не утащить сборки инструментов (ILCompiler.*, crossgen2, System.CommandLine...).
    # Источник имён — общий фреймворк Microsoft.NETCore.App того SDK, которым
    # собирается форк (global.json форка): это и есть runtime pack, без
    # System.Private.CoreLib — те же ~171 сборки. Где стоит SDK (в .dotnet форка
    # или в системе), спрашиваем у dotnet --list-runtimes, а не угадываем путь.
    # Нативные файлы из него (coreclr.dll, clrjit.dll, msquic.dll...) отсекаются
    # по содержимому: в fx и tpa.txt идут только управляемые сборки, на любом хосте
    # одинаково — на Windows это .dll, на unix .so/.dylib, раньше их разделял
    # только фильтр по расширению, и образы с разных хостов отличались.
    # Байты — из crossgen2_publish; сборка, которой там нет, пропускается с
    # предупреждением, а не подменяется стоковой.
    function Test-ManagedAssembly([string]$Path) {
        try { [void][System.Reflection.AssemblyName]::GetAssemblyName($Path); return $true }
        catch { return $false }
    }
    $fxNameSource = $null
    if (Test-Path -LiteralPath $forkFxWinSrc) {
        # --list-runtimes показывает рантаймы той установки, чей это muxer, —
        # global.json на это не влияет. Поэтому сперва .dotnet форка (его ставит
        # Arcade), иначе системный dotnet (если SDK форка стоит в системе).
        $forkDotnet = Join-Path $repoRoot "dotnet-runtime-sharpos\.dotnet\dotnet"
        if (Test-Path -LiteralPath "$forkDotnet.exe") { $forkDotnet = "$forkDotnet.exe" }
        if (-not (Test-Path -LiteralPath $forkDotnet)) { $forkDotnet = 'dotnet' }
        $runtimes = & $forkDotnet --list-runtimes 2>$null
        # Строка вида: Microsoft.NETCore.App 10.0.5 [C:\...\shared\Microsoft.NETCore.App]
        $netcore = $runtimes | Where-Object { $_ -match '^Microsoft\.NETCore\.App (10\.\S+) \[(.+)\]$' } |
                   ForEach-Object { [pscustomobject]@{ Version = $Matches[1]; Dir = Join-Path $Matches[2] $Matches[1] } } |
                   Sort-Object { [version]($_.Version -replace '-.*$', '') } -Descending | Select-Object -First 1
        if ($netcore -and (Test-Path -LiteralPath $netcore.Dir)) { $fxNameSource = $netcore.Dir }
    }
    if ($fxNameSource) {
        if (Test-Path -LiteralPath $fxDest) { Remove-Item -LiteralPath $fxDest -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $fxDest | Out-Null
        $copied = 0
        $skipped = @()
        Get-ChildItem -LiteralPath $fxNameSource -Filter *.dll |
            Where-Object { $_.Name -ne "System.Private.CoreLib.dll" -and (Test-ManagedAssembly $_.FullName) } |
            ForEach-Object {
                $name = $_.Name
                $winSrc = Join-Path $forkFxWinSrc $name
                if (Test-Path -LiteralPath $winSrc) {
                    Copy-Item -LiteralPath $winSrc -Destination (Join-Path $fxDest $name) -Force
                    $copied++
                } else {
                    $skipped += $name
                }
            }
        Write-Host "Prepared framework: \sharpos\fx\ ($copied dll; names from Microsoft.NETCore.App $($netcore.Version))"
        if ($skipped.Count) {
            Write-Warning "fx: $($skipped.Count) сборок из списка нет в crossgen2_publish, пропущены: $($skipped -join ', ')"
        }
    }
    else {
        Write-Warning "fork fx unavailable - Stage A normal hosting unavailable"
        Write-Warning "  names: Microsoft.NETCore.App 10.x из dotnet --list-runtimes (в каталоге форка)"
        Write-Warning "  bytes: $forkFxWinSrc (crossgen2_publish; собирается сабсетом clr форка)"
    }

    # Гейт выше закрыт здесь намеренно. Раньше он охватывал ещё две вещи, к fx
    # отношения не имеющие: сборку приложений и генерацию tpa.txt. Без
    # coreclr-pack терялось всё сразу — в том числе PowerShellBootstrap, который
    # снимает блокировку языкового режима, и сам список сборок. Ядро при этом
    # запускало pwsh.dll, тот не мог разрешить зависимости по имени и вставал
    # молча: ни строки на обоих последовательных портах, машина жива и тикает.
    # Когда fx на месте, ничего не меняется: имена из него по-прежнему кладутся
    # в tpa.txt первыми и побеждают одноимённые из дистрибутива pwsh.

    # Build the normal app (stock SDK, normal references). If project missing,
    # create a vanilla `dotnet new console`. It is the census the kernel runs at
    # boot (Probes.HostedRunAtBoot), so a -NoTests image goes without it.
    # Every hosted assembly below lands in tpa.txt only when it is on the ESP.
    $tpaApps = @()
    if (-not $NoTests) {
        if (-not (Test-Path -LiteralPath (Join-Path $normalProj "NormalHello.csproj"))) {
            New-Item -ItemType Directory -Force -Path $normalProj | Out-Null
            Push-Location $normalProj; & dotnet new console -n NormalHello -o . | Out-Null; Pop-Location
        }
        Push-Location $normalProj; & dotnet build -c Release | Out-Null; Pop-Location
        if (Test-Path -LiteralPath $normalDllSrc) {
            Copy-Item -LiteralPath $normalDllSrc -Destination (Join-Path $espSharpOSDir "NormalHello.dll") -Force
            $tpaApps += 'NormalHello'
            $h = (Get-FileHash -LiteralPath $normalDllSrc -Algorithm SHA256).Hash
            Write-Host "Prepared NormalHello.dll (stock dotnet build) sha256=$h"
        } else {
            Write-Warning "NormalHello.dll not found at $normalDllSrc"
        }
    }

    # Build PowerShellBootstrap shim — managed wrapper that forces
    # SystemPolicy → None via reflection, then forwards to ManagedPSEntry.
    if (Test-Path -LiteralPath (Join-Path $psBootstrapProj "PowerShellBootstrap.csproj")) {
        Push-Location $psBootstrapProj; & dotnet build -c Release | Out-Null; Pop-Location
        if (Test-Path -LiteralPath $psBootstrapDllSrc) {
            Copy-Item -LiteralPath $psBootstrapDllSrc -Destination (Join-Path $espSharpOSDir "PowerShellBootstrap.dll") -Force
            $tpaApps += 'PowerShellBootstrap'
            $bh = (Get-FileHash -LiteralPath $psBootstrapDllSrc -Algorithm SHA256).Hash
            Write-Host "Prepared PowerShellBootstrap.dll sha256=$bh"
        } else {
            Write-Warning "PowerShellBootstrap.dll not found at $psBootstrapDllSrc"
        }
    } else {
        Write-Warning "PowerShellBootstrap project not found at $psBootstrapProj"
    }

    # Benchmarks (step 168): a stock console app, run from the launcher when a
    # number is wanted. Its [perf] lines and the kernel's are gathered by
    # tools/perf_report.ps1. Tests only.
    $benchProj   = Join-Path $repoRoot "apps_managed\Bench"
    $benchDllSrc = Join-Path $benchProj "bin\Release\net10.0\Bench.dll"
    if (-not $NoTests -and (Test-Path -LiteralPath (Join-Path $benchProj "Bench.csproj"))) {
        Push-Location $benchProj; & dotnet build -c Release | Out-Null; Pop-Location
        if (Test-Path -LiteralPath $benchDllSrc) {
            Copy-Item -LiteralPath $benchDllSrc -Destination (Join-Path $espSharpOSDir "Bench.dll") -Force
            $tpaApps += 'Bench'
            $bh = (Get-FileHash -LiteralPath $benchDllSrc -Algorithm SHA256).Hash
            Write-Host "Prepared Bench.dll sha256=$bh"
        } else {
            Write-Warning "Bench.dll not found at $benchDllSrc"
        }
    }

    # How a hosted program dies (FailFast, unhandled, Exit): one project built
    # under three names, the name picks the case. Tests only.
    $hostedFaultNames = @()
    $hostedFaultProj = Join-Path $repoRoot "apps_managed\HostedFault"
    if (-not $NoTests -and (Test-Path -LiteralPath (Join-Path $hostedFaultProj "HostedFault.csproj"))) {
        foreach ($n in @('HostedFailFast', 'HostedThrow', 'HostedExit')) {
            Push-Location $hostedFaultProj; & dotnet build -c Release "-p:AssemblyName=$n" | Out-Null; Pop-Location
            $src = Join-Path $hostedFaultProj "bin\$n\Release\net10.0\$n.dll"
            if (Test-Path -LiteralPath $src) {
                Copy-Item -LiteralPath $src -Destination (Join-Path $espSharpOSDir "$n.dll") -Force
                $hostedFaultNames += $n
            } else {
                Write-Warning "$n.dll not found at $src"
            }
        }
        Write-Host "Prepared hosted fault probes: $($hostedFaultNames -join ', ')"
    }

    # StarlingProbe: низ движка Starling (HTML/DOM/CSS/раскладка/display-list)
    # на hosted-ярусе. Сборки Starling лежат в payloads/starling/ — их кладёт
    # tools/build_starling.ps1; в гит они не попадают, как WAD и pwsh. Верхние слои
    # движка (Engine, Bindings) не везём: им нужны net11, Wasmtime и сеть.
    $starlingLib  = Join-Path $repoRoot "payloads\starling"
    $starlingDest = Join-Path $espSharpOSDir "starling"
    $probeProj    = Join-Path $repoRoot "apps_managed\StarlingProbe"
    $probeDllSrc  = Join-Path $probeProj "bin\Release\net10.0\StarlingProbe.dll"
    if ((Test-Path -LiteralPath $starlingLib) -and
        (Test-Path -LiteralPath (Join-Path $probeProj "StarlingProbe.csproj"))) {
        Push-Location $probeProj; & dotnet build -c Release | Out-Null; Pop-Location
        New-Item -ItemType Directory -Force -Path $starlingDest | Out-Null
        $n = 0
        Get-ChildItem -LiteralPath $starlingLib -Filter *.dll | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $starlingDest $_.Name) -Force
            $n++
        }
        if (Test-Path -LiteralPath $probeDllSrc) {
            Copy-Item -LiteralPath $probeDllSrc -Destination (Join-Path $espSharpOSDir "StarlingProbe.dll") -Force
            $tpaApps += 'StarlingProbe'
            $ph = (Get-FileHash -LiteralPath $probeDllSrc -Algorithm SHA256).Hash
            Write-Host "Prepared StarlingProbe.dll sha256=$ph (+$n сборок Starling)"
        } else {
            Write-Warning "StarlingProbe.dll not found at $probeDllSrc"
        }
    }

    # Generate TPA list: SPC (root) + every fx dll + every pwsh/* dll + the
    # app. Semicolon-sep, virtual-drive C:\sharpos\ paths so BCL's
    # Path.IsPathFullyQualified accepts them. SharpOSHost_FileOpen strips the
    # C:\ prefix transparently.
    #
    # All pwsh/*.dll are added so PowerShell-internal assembly resolution
    # finds them by NAME via TPABinder (CoreCLR picks the path from TPA).
    # Without pwsh/* in TPA, PowerShell falls back to constructing paths
    # itself ($PSHome + filename) and hits a Path.Join bug that doubles the
    # prefix into "C:\sharpos\C:\sharpos\pwsh\X.dll".
    $tpa = New-Object System.Text.StringBuilder
    [void]$tpa.Append('C:\sharpos\System.Private.CoreLib.dll')
    $fxNames = @{}
    # Каталога может не быть — тогда весь фреймворк берётся из дистрибутива pwsh,
    # он самодостаточный и несёт все 300 сборок.
    if (Test-Path -LiteralPath $fxDest) {
        Get-ChildItem -LiteralPath $fxDest -Filter *.dll | ForEach-Object {
            [void]$tpa.Append(';C:\sharpos\fx\' + $_.Name)
            $fxNames[$_.Name] = $true
        }
    }
    # Add pwsh/*.dll skipping (a) the duplicate SPC and (b) any dll already
    # provided by fx/ (169 of 300 pwsh dlls overlap with fx — those keep
    # the fx variant; CoreCLR would honor the first TPA entry anyway).
    # Список — по самому дистрибутиву, а не по \sharpos\pwsh в ESP: туда сборки
    # копируются ниже, уже после этого места. Со списком по ESP свежая сборка
    # давала TPA без единой сборки pwsh, а повторная — список из остатков прошлого
    # прогона (в том числе другой версии pwsh).
    if ($pwshDist) {
        Get-ChildItem -LiteralPath $pwshDist.FullName -Filter *.dll | ForEach-Object {
            if ($_.Name -eq 'System.Private.CoreLib.dll') { return }
            if ($fxNames.ContainsKey($_.Name)) { return }
            [void]$tpa.Append(';C:\sharpos\pwsh\' + $_.Name)
        }
    }
    foreach ($n in $tpaApps + $hostedFaultNames) { [void]$tpa.Append(";C:\sharpos\$n.dll") }
    # Сборки Starling — по той же схеме, что pwsh: всё в TPA по имени,
    # дубликаты fx пропускаем (побеждает вариант из fx).
    if (Test-Path -LiteralPath $starlingDest) {
        Get-ChildItem -LiteralPath $starlingDest -Filter *.dll | ForEach-Object {
            if ($fxNames.ContainsKey($_.Name)) { return }
            [void]$tpa.Append(';C:\sharpos\starling\' + $_.Name)
        }
    }
    [System.IO.File]::WriteAllText((Join-Path $espSharpOSDir "tpa.txt"), $tpa.ToString())
    Write-Host "Prepared \sharpos\tpa.txt (length=$($tpa.Length))"
    # A hosted assembly this layout leaves out (a -NoTests image after a test
    # one, Starling gone from payloads) must not stay on the ESP from before.
    foreach ($n in @('NormalHello', 'Bench', 'StarlingProbe', 'HostedFailFast', 'HostedThrow', 'HostedExit')) {
        $p = Join-Path $espSharpOSDir "$n.dll"
        if (($tpaApps + $hostedFaultNames) -notcontains $n -and (Test-Path -LiteralPath $p)) {
            Remove-Item -LiteralPath $p -Force
            Write-Host "Removed stale hosted assembly: \sharpos\$n.dll"
        }
    }

    # PowerShell distribution. Staged from payloads\pwsh\<dist>\ rather than
    # copied by hand once, because which build is on the image decides whether its
    # precompiled code is used at all: assemblies carry a ReadyToRun format version,
    # and the runtime loads only its own. A 7.5 distribution (format 10) against
    # this runtime (format 16, .NET 10) has every one of its assemblies rejected,
    # and System.Management.Automation alone is 19 MB that then gets compiled from
    # scratch on every start — the long startup and the pause on a first-time
    # command both came from exactly that.
    #
    # System.Private.CoreLib is deliberately NOT taken from the distribution: that
    # assembly and the runtime binary are one unit, built together and agreeing on
    # internal layout. Ours stays.
    if ($pwshDist) {
        $pwshEsp = Join-Path $espSharpOSDir "pwsh"
        New-Item -ItemType Directory -Force -Path $pwshEsp | Out-Null
        $staged = 0
        # The distribution's .exe files stay out: pwsh.exe is the Windows apphost
        # (hostfxr -> pwsh.dll), createdump.exe a dump tool. The kernel runs
        # pwsh.dll itself, so neither is ever started here; copies an earlier
        # build left on the ESP go too.
        Get-ChildItem -LiteralPath $pwshEsp -Filter *.exe -File -ErrorAction SilentlyContinue | Remove-Item -Force
        foreach ($f in Get-ChildItem -LiteralPath $pwshDist.FullName -File) {
            if ($f.Name -eq "System.Private.CoreLib.dll") { continue }
            if ($f.Extension -eq ".exe") { continue }
            Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $pwshEsp $f.Name) -Force
            $staged++
        }
        Write-Host "Prepared PowerShell: $($pwshDist.Name) -> \sharpos\pwsh\ ($staged files, CoreLib kept ours)"
    }
    else {
        # Молча этот случай пропускать нельзя: ядро всё равно вызовет
        # coreclr_execute_assembly(\sharpos\pwsh\pwsh.dll), файла не окажется, и
        # загрузка встанет без сообщения ни на одном из последовательных портов.
        Write-Warning "payloads\pwsh\ пуст — PowerShell в образ не попадёт, и загрузка встанет на запуске pwsh.dll"
        Write-Warning "  Скачайте дистрибутив win-x64 по инструкции из README (раздел про payloads)."
    }
}
# step137: ELF apps removed. No ELF images are generated or staged anymore;
# actively delete any stale ELF images + .abi sidecars from a prior ESP so the
# launcher only ever sees PE apps. (Fetch is dormant until its PE migration.)
foreach ($staleElf in @("HELLO.ELF", "ABIINFO.ELF", "MARKER.ELF", "HELLOCS.ELF", "FETCH.ELF", "APP.ELF")) {
    $stalePath = Join-Path $espBootDir $staleElf
    if (Test-Path -LiteralPath $stalePath) { Remove-Item -LiteralPath $stalePath -Force }
    if (Test-Path -LiteralPath "$stalePath.abi") { Remove-Item -LiteralPath "$stalePath.abi" -Force }
}
# Programs that are gone: SYSINFO merged into FETCH (step216).
foreach ($staleExe in @("SYSINFO.EXE")) {
    $stalePath = Join-Path $espDirs['bin'] $staleExe
    if (Test-Path -LiteralPath $stalePath) { Remove-Item -LiteralPath $stalePath -Force }
}

# step137/138: freestanding win-x64 PE apps (built by build.ps1). Stage each
# to ESP as <NAME>.EXE; the
# kernel dispatches on the MZ magic to PeLoader. Absent build output just skips
# (that app won't appear in the launcher).
#
# The .abi sidecar is gone: an app's ABI record now travels inside the file, in
# its own manifest resource (apps_native/sdk/SharpAppManifest.props). Two files
# could be separated by a copy, and a missing one meant a silent fall back to
# V1 — the failure looked like the app misbehaving rather than like a file left
# behind. Stale sidecars from earlier builds are deleted below.
# Выводится, а не выписывается. Ровно те же девять имён, что стояли здесь
# руками: у всех ESP-имя это Short в верхнем регистре (FetchApp -> FETCH,
# DoomApp -> DOOM, TriCNESApp -> TRICNES). Список был вторым реестром рядом с
# tools/Apps.ps1, и они разошлись при первом же новом приложении: оно
# собралось, потому что его находит Get-SharpOsApps, и не попало на образ,
# потому что сюда его никто не вписал.
. (Join-Path $repoRoot "tools/Apps.ps1")
$peApps = @(
    Get-SharpOsApps -RepoRoot $repoRoot |
        # none — не на образ; tests — только в сборке с тестами.
        Where-Object { $_.Category -ne 'none' -and -not ($NoTests -and $_.Category -eq 'tests') } |
        ForEach-Object {
        # Относительный, как и прежние записи: ниже цикл делает
        # Join-Path $repoRoot $peApp.Src, и абсолютный путь его сломал бы.
        $folder = (Split-Path -Path $_.Project -Parent).Substring($repoRoot.Length).TrimStart('\', '/')
        # Длинное имя — запись LFN: mcopy её пишет, наш FAT читает и пишет
        # (step208); до того имя обязано было быть 8.3.
        $image  = $_.ImageName.ToUpperInvariant()
        @{
            Src      = (Join-Path (Join-Path $folder "bin\Release\out-win-x64") "$($_.Name).exe")
            Dest     = "$image.EXE"
            Category = $_.Category
            Folder   = $folder
        }
    }
)
# Заготовка ESP живёт между сборками: программа, которой больше нет в этом
# списке (переименована, ушла в none, /tests в -NoTests), иначе осталась бы на
# образе под старым именем.
foreach ($dir in @('bin', 'tests', 'games')) {
    $wanted = @($peApps | Where-Object { $_.Category -eq $dir } | ForEach-Object { $_.Dest })
    Get-ChildItem -LiteralPath $espDirs[$dir] -Filter '*.EXE' -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notin $wanted } |
        ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force; Write-Host "Removed stale app: $dir/$($_.Name)" }
}
if ($NoTests) {
    Remove-Item -LiteralPath $espDirs['tests'] -Recurse -Force
}
Write-Host "на образ: $(($peApps | ForEach-Object { "$($_.Category)/$($_.Dest)" }) -join ' ')"
foreach ($peApp in $peApps) {
    if (-not $espDirs.ContainsKey($peApp.Category) -or $peApp.Category -in @('config', 'home', 'system')) {
        throw "приложение $($peApp.Dest): неизвестная категория '$($peApp.Category)' — bin, tests или games"
    }
    $peSrc = Join-Path $repoRoot $peApp.Src
    $peDst = Join-Path $espDirs[$peApp.Category] $peApp.Dest

    # Anything left where apps used to be staged: remove it, or the launcher
    # would list two copies and run whichever it found first.
    $peStale = Join-Path $espBootDir $peApp.Dest
    if (Test-Path -LiteralPath $peStale) { Remove-Item -LiteralPath $peStale -Force }
    if (Test-Path -LiteralPath $peSrc) {
        Copy-Item -LiteralPath $peSrc -Destination $peDst -Force
        Write-Host "Prepared app PE: $peDst"
    }
    elseif ($peApp.Dest -eq "LAUNCHER.EXE") {
        # Без лаунчера образ грузится в пустоту. Так бывает, когда
        # build.ps1 не запускали или ILC не смог стартовать (NixOS без nix-ld).
        Write-Warning "LAUNCHER.EXE не собран ($peSrc) — запустите pwsh ./build.ps1 launcher"
    }
    if (Test-Path -LiteralPath "$peDst.abi") {
        Remove-Item -LiteralPath "$peDst.abi" -Force
    }
}

# Files an app reads, kept beside its sources (step207): <App>\esp\* go into
# the app's own folder on the image, subfolders kept (LUA's \bin\lua\*.lua).
# DATATEST's sample externalpipe files live there — the bytes a past build
# wrote, which every build after it must still read.
foreach ($peApp in $peApps) {
    $appEsp = Join-Path (Join-Path $repoRoot $peApp.Folder) "esp"
    if (-not (Test-Path -LiteralPath $appEsp)) { continue }
    foreach ($dataFile in Get-ChildItem -LiteralPath $appEsp -File -Recurse) {
        $relative = $dataFile.FullName.Substring($appEsp.Length).TrimStart([char]92, [char]47)
        $dataDst = Join-Path $espDirs[$peApp.Category] $relative
        $dataDir = Split-Path -Parent $dataDst
        if (-not (Test-Path -LiteralPath $dataDir)) { New-Item -ItemType Directory -Path $dataDir -Force | Out-Null }
        Copy-Item -LiteralPath $dataFile.FullName -Destination $dataDst -Force
        Write-Host "Prepared app data: $($peApp.Category)/$($relative.Replace([char]92, [char]47))"
    }
}

# The configuration file the kernel reads (BootConfig, step207): the
# environment it gives what it starts, and what it starts. With -Autorun the
# shell runs the battery script and the machine powers off; without it the
# launcher. Written every build, so a normal build after an -Autorun one does
# not keep booting headless.
$autorunDst = Join-Path $espDirs['config'] "autorun.sh"
$init = '/bin/LAUNCHER.EXE'
$buildInfo = 'off'
if (Test-Path -LiteralPath $autorunDst) { Remove-Item -LiteralPath $autorunDst -Force }
if ($Autorun) {
    $autorunSrc = if ($AutorunScript) { (Resolve-Path -LiteralPath $AutorunScript).Path } else { Join-Path $repoRoot "apps_native\Shell\autorun.sh" }
    if (Test-Path -LiteralPath $autorunSrc) {
        Copy-Item -LiteralPath $autorunSrc -Destination $autorunDst -Force
        $init = '/bin/SHELL.EXE /config/autorun.sh'
        $buildInfo = 'on'
        Write-Host "Prepared autorun script: $autorunDst"
    } else {
        Write-Host "Autorun requested but $autorunSrc is missing — skipping"
    }
}
# UTC (release 0.1): an image is the same whoever built it; a user sets TZ
# in system.env for local time. Before, the builder's own offset went in.
$tzOffset = '+00:00'
$searchPath = if ($NoTests) { 'PATH=/bin;/games' } else { 'PATH=/bin;/tests;/games' }
$systemEnv = @(
    '# SharpOS: what the kernel starts after boot, and the environment it gives',
    '# everything it starts (OS/src/Kernel/Process/BootConfig.cs). Written by',
    '# run_build.ps1. The .env format of Docker Compose: NAME=value, quotes,',
    '# $NAME and ${NAME:-default} (std-no-runtime/Formats/Dotenv).',
    $searchPath,
    'HOME=/home',
    "TZ=$tzOffset",
    "INIT=$init",
    "BUILDINFO=$buildInfo",
    '# The inspector at the prompt (step237; export changes them at once):',
    '# auto - objects open it, on - open from the start, off - F12 or inspect only;',
    '# width in percent of the screen; commands kept; levels a lone object opens',
    '# first (auto: as many as the panel holds); on - a run of objects is a summary line.',
    'INSPECTOR=auto',
    'INSPECTOR_WIDTH=40',
    'INSPECTOR_KEEP=16',
    'INSPECTOR_DEPTH=auto',
    'INSPECTOR_SUMMARY=on'
) -join "`n"
[System.IO.File]::WriteAllText((Join-Path $espDirs['config'] "system.env"), $systemEnv + "`n", (New-Object System.Text.UTF8Encoding($false)))
# The name it had before it was .env: left there it would look like the one in force.
$oldCfg = Join-Path $espDirs['config'] "system.cfg"
if (Test-Path -LiteralPath $oldCfg) { Remove-Item -LiteralPath $oldCfg -Force }
Write-Host "Prepared config: INIT=$init"

# Payload staging. Game data — IWADs, cartridges — lives in payloads\ at the
# repo root, one folder for everything a build needs to hand to the apps. The
# tree is gitignored: none of it is repo material, and some of it is not ours
# to distribute. See payloads\README.md.
#
# Routed to the ESP by extension, because the extension already says what the
# file is and asking anyone to remember a second rule is how folders get put in
# the wrong place:
#   *.wad -> \games\<NAME>.WAD     (ManagedDoom probes beside itself for known IWADs)
#   *.nes -> \games\<NAME>.NES     (the emulators take the path; launcher tile each)
#
# Cartridges also come from the repository: free homebrew vendored with its
# licence (vendor\AccuracyCoin, vendor\FamiDash, step245). A payload of the same
# name wins.
$payloadDir = Join-Path $repoRoot "payloads"
$roms = @{}
foreach ($vendoredRom in @("vendor\AccuracyCoin\AccuracyCoin.nes", "vendor\FamiDash\famidash.nes")) {
    $romFile = Get-Item -LiteralPath (Join-Path $repoRoot $vendoredRom) -ErrorAction SilentlyContinue
    if ($romFile) { $roms[$romFile.Name.ToUpperInvariant()] = $romFile }
}
if (Test-Path -LiteralPath $payloadDir) {
    foreach ($wad in Get-ChildItem -LiteralPath $payloadDir -Filter "*.wad") {
        $wadDst = Join-Path $espDirs['games'] $wad.Name.ToUpperInvariant()
        Copy-Item -LiteralPath $wad.FullName -Destination $wadDst -Force
        Write-Host "Prepared IWAD: $wadDst"
    }
    foreach ($rom in Get-ChildItem -LiteralPath $payloadDir -Filter "*.nes") {
        $roms[$rom.Name.ToUpperInvariant()] = $rom
    }
}
foreach ($romName in ($roms.Keys | Sort-Object)) {
    Copy-Item -LiteralPath $roms[$romName].FullName -Destination (Join-Path $espDirs['games'] $romName) -Force
    Write-Host "Prepared cartridge: $romName"
}
# DOOM's music (step250): ManagedDoom's default SoundFont, from vendor\TimGM6mb
# (GPL-2.0, as DOOM is), beside DOOM.EXE where SharpMusic looks for it.
$soundFont = Join-Path $repoRoot "vendor\TimGM6mb\TimGM6mb.sf2"
if (Test-Path -LiteralPath $soundFont) {
    Copy-Item -LiteralPath $soundFont -Destination (Join-Path $espDirs['games'] "TimGM6mb.sf2") -Force
    Write-Host "Prepared SoundFont: TimGM6mb.sf2"
}
# The single slot of earlier builds: left there it would be a cartridge nobody named.
$oldSlot = Join-Path $espDirs['games'] "GAME.NES"
if (-not $roms.ContainsKey("GAME.NES") -and (Test-Path -LiteralPath $oldSlot)) {
    Remove-Item -LiteralPath $oldSlot -Force
}

# Game data from earlier builds, back when applications were staged beside the
# firmware entry point. Left there it would be dead weight on the image, and the
# kind that reads as "the WAD is on the disk" while the app looks elsewhere.
foreach ($stalePayload in @(Get-ChildItem -LiteralPath $espBootDir -Filter "*.WAD" -ErrorAction SilentlyContinue)) {
    Remove-Item -LiteralPath $stalePayload.FullName -Force
}
$staleRom = Join-Path $espBootDir "GAME.NES"
if (Test-Path -LiteralPath $staleRom) { Remove-Item -LiteralPath $staleRom -Force }



Write-Host "Prepared EFI image: $bootx64"
}   # end of the build (-NoBuild skips it)

if ($NoRun) {
    Write-Host "NoRun set: build finished, QEMU launch skipped."
    exit 0
}

Write-Host "Launching QEMU..."
Write-Host "Firmware: $OvmfCode"
Write-Host "COM1 is attached to this terminal (stdio chardev, muxed with the monitor)."
# COM3 carries what programs print (the launcher, its children, PowerShell,
# the census); COM1 keeps the kernel log. Kept in a file next to last_build.log
# rather than on this terminal: two streams on one console are the mix this
# split removes.
$appLog = Join-Path $repoRoot "last_app.log"
$errLog = Join-Path $repoRoot "last_err.log"
$kernelLog = Join-Path $repoRoot "last_kernel.log"
Write-Host "COM1 (kernel log) also -> $kernelLog"
Write-Host "COM3 (program output) -> $appLog"
Write-Host "COM4 (program errors) -> $errLog"
Write-Host "Exit QEMU: Ctrl+], then X; if hotkeys are blocked, run .\run_build.ps1 -Stop in another terminal."
if (-not $localOvmfVars) {
    Write-Host "OVMF_VARS file was not found; booting without persistent UEFI variable store."
}

$originalWindowTitle = $null
$windowTitleSet = $false
if ($Host -and $Host.UI -and $Host.UI.RawUI) {
    $sharpOsTitle = [string]::Concat([char]0x0428, [char]0x0430, [char]0x0440, [char]0x043F, [char]0x043E, [char]0x0441)
    $originalWindowTitle = $Host.UI.RawUI.WindowTitle
    $Host.UI.RawUI.WindowTitle = $sharpOsTitle
    $windowTitleSet = $true
}

# OVMF SerialDxe mirrors ConOut to COM1 as UTF-8.
# Switch the terminal to UTF-8 so box-drawing chars render correctly.
$savedOutputEncoding = [Console]::OutputEncoding
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$savedInputEncoding = [Console]::InputEncoding
[Console]::InputEncoding = [System.Text.Encoding]::UTF8

Push-Location $qemuWorkDir
try {
    # The PC speaker into the same audio backend as the card (step248).
    $pcspk = if ($Audio -or $AudioWav) { ",pcspk-audiodev=snd0" } else { "" }
    $machineArgs = if ($NoPs2) {
        @("-machine", "q35,accel=$Accel,i8042=off$pcspk")
    } else {
        @("-machine", "q35,accel=$Accel$pcspk")
    }
    # +nx: expose the NX/XD bit to firmware and OS (required for NX memory
    # protection policy). "max" has it already; anything else passed via -Cpu
    # has to include it.
    $cpuArgs = @("-cpu", $Cpu)

    # GUI-режим по $env:SHARPOS_GUI=1: окно (GOP framebuffer) + serial в
    # ЭТОТ терминал (PowerShell) одновременно. OVMF ConSplitter веером
    # шлёт ConOut и в GOP (окно), и в COM1 (-serial stdio → PowerShell);
    # наш 16550-драйвер пишет COM1 напрямую → тоже сюда. Tee-Object на
    # serial-лог продолжает работать. Headless-дефолт (CI/лог-воркфлоу)
    # без изменений — те же -nographic/mon:stdio.
    # -vga std в ОБЕИХ ветках: framebuffer-адаптер должен существовать
    # всегда (OVMF поднимает GOP на нём). Видимость = отдельный выбор:
    # headless (-nographic) — GOP реален, но не отображается; GUI — окно.
    # -Resolution reproduces a big panel locally instead of debugging one
    # through photographs of somebody else's screen. The mode is offered to
    # the firmware as EDID; OVMF then picks it and hands us that framebuffer.
    # Video memory has to grow with it — 3840x2160x4 is 33 MB, and the 16 MB
    # default silently leaves the mode unavailable.
    $vgaArgs = @("-vga", "std")
    if ($Resolution) {
        $parts = $Resolution -split 'x'
        if ($parts.Count -ne 2) { throw "Resolution must look like 3840x2160" }
        $xres = [int]$parts[0]
        $yres = [int]$parts[1]
        # bochs-display, NOT virtio-vga. virtio does honour the requested
        # resolution, but it has no linear framebuffer: the screen only
        # updates when the guest sends a transfer command. The firmware does
        # that for us, we do not — post-EBS the result was visible tearing and
        # a fraction of the frame rate. bochs-display scans out of memory
        # directly, which is what every drawing path here assumes.
        #
        # The mode itself is chosen by the kernel through GOP (UefiGop), so
        # xres/yres here only decide what the firmware offers.
        $vgamemMb = [math]::Max(16, [math]::Ceiling($xres * $yres * 4 / 1MB) * 2)
        $vgaArgs = @(
            "-vga", "none",
            "-device", "bochs-display,edid=on,xres=$xres,yres=$yres,vgamem=$($vgamemMb * 1MB)")
        # Write-Output, not Write-Host: the host stream does not reach the
        # transcript, so this was invisible in the log exactly when it was
        # needed.
        Write-Output "Display: offering ${xres}x${yres} (bochs-display, vgamem ${vgamemMb} MB)"
    }

    # COM1 stays on this terminal and is copied to last_kernel.log by QEMU
    # itself (chardev logfile): the kernel log used to exist only in the
    # terminal's scrollback, so reading it meant pasting it by hand.
    if ($env:SHARPOS_GUI -eq '1') {
        $displayArgs = $vgaArgs + @(
            "-chardev", "stdio,id=com1,logfile=$kernelLog",
            "-serial", "chardev:com1")
    } else {
        $displayArgs = $vgaArgs + @(
            "-nographic",
            "-chardev", "stdio,id=com1,mux=on,logfile=$kernelLog",
            "-serial", "chardev:com1",
            "-mon", "chardev=com1,mode=readline",
            "-echr", "0x1d")
    }
    # The program port is COM3 (index 2 = 0x3E8, IRQ 4), not a second -serial:
    # that would be COM2, and the firmware mirrors its console onto COM2 —
    # the program log would open with a copy of the whole boot.
    # COM4 (index 3 = 0x2E8) is the programs' error stream, also off the
    # firmware's list.
    $displayArgs += @(
        "-chardev", "file,id=progout,path=$appLog",
        "-device", "isa-serial,chardev=progout,index=2",
        "-chardev", "file,id=progerr,path=$errLog",
        "-device", "isa-serial,chardev=progerr,index=3")

    # With the i8042 gone the guest has no keyboard at all unless one is
    # attached over USB — which is the point: firmware can drive it, we cannot.
    if ($NoPs2 -or $Usb -or $UsbOnly) {
        $displayArgs += @("-device", "qemu-xhci", "-device", "usb-kbd", "-device", "usb-mouse")

        # -UsbOnly puts the real ESP on the stick and leaves no SATA disk, so
        # the firmware boots from USB and the kernel must mount it through its
        # own stack — the shape of the test machines. Plain -Usb attaches a
        # throwaway copy instead, exercising the storage path without putting
        # the disk we boot from behind two drivers at once.
        $stickImage = if ($UsbOnly) { "esp.img" } else { "usbstick.img" }
        # cache=unsafe on both disks (step208): the guest's flushes (FLUSH
        # CACHE, SYNCHRONIZE CACHE - one per closed file) are still sent and
        # answered, but no longer flush the image file on the host. The first
        # one after boot flushed the whole freshly built 512 MB image - 2.8 s
        # under WHPX, the machine standing still while the disk command waited.
        # The image is rebuilt every run; host-crash durability buys nothing.
        $displayArgs += @(
            "-drive", "if=none,id=usbstick,format=raw,cache=unsafe,file=$stickImage",
            "-device", "usb-storage,drive=usbstick")
    }

    if ($AudioWav -or $Audio) {
        $backend = if ($AudioWav) { "wav,id=snd0,path=$AudioWav" } else { "dsound,id=snd0" }
        $card = if ($AudioCard -eq "ac97") { @("-device", "AC97,audiodev=snd0") }
                else { @("-device", "ich9-intel-hda", "-device", "hda-output,audiodev=snd0") }
        $displayArgs += @("-audiodev", $backend) + $card
    }

    $qemuArgs = $machineArgs + $cpuArgs + @("-m", "$MemoryMb") + $displayArgs + @(
        "-net", "none",
        "-no-reboot",
        "-qmp", "tcp:127.0.0.1:$QmpPort,server,nowait"
    )

    if ($Accel -eq "whpx") {
        # WHPX cannot emulate OVMF's writes to its flash ("Failed to emulate
        # MMIO access"): the firmware goes in as ROM — variables, then code,
        # one image — and nothing it stores outlives the run.
        $ovmfRom = "firmware/OVMF.fd"
        $romBytes = [System.IO.File]::ReadAllBytes((Join-Path $qemuWorkDir "firmware/OVMF_VARS.fd")) +
                    [System.IO.File]::ReadAllBytes((Join-Path $qemuWorkDir "firmware/OVMF_CODE.fd"))
        [System.IO.File]::WriteAllBytes((Join-Path $qemuWorkDir $ovmfRom), $romBytes)
        $qemuArgs += @("-bios", $ovmfRom)
    } else {
        $qemuArgs += @("-drive", "if=pflash,format=raw,readonly=on,file=firmware/OVMF_CODE.fd")
        if ($localOvmfVars) {
            $qemuArgs += @("-drive", "if=pflash,format=raw,file=firmware/OVMF_VARS.fd")
        }
    }

    # A real FAT32 image rather than VVFAT: QEMU's fat:rw: does not store a
    # filesystem, it synthesises one and maps guest writes back onto host files,
    # which makes it worthless as a target for our own FAT writer. Falls back to
    # VVFAT when mtools are missing so a clone without MSYS2 still boots.
    . (Join-Path $repoRoot "tools\New-EspImage.ps1")
    $espImage = Join-Path $qemuWorkDir "esp.img"
    # -NoBuild: the image the last run left, guest's writes included.
    $checkedImage = $null
    # The battery writes big files of its own: a kernel with tests keeps 512.
    if ($EspImageSizeMb -le 0 -and -not $NoTests) { $EspImageSizeMb = 512 }
    if ($EspImageSizeMb -le 0) {
        $content = (Get-ChildItem -LiteralPath (Join-Path $qemuWorkDir "esp") -Recurse -File -Force | Measure-Object -Property Length -Sum).Sum
        $mb = [int][Math]::Ceiling(($content * 1.25) / 1MB) + 64
        $EspImageSizeMb = [int]([Math]::Ceiling($mb / 16.0) * 16)
    }
    if ($NoBuild -or (New-EspImage -SourceDir (Join-Path $qemuWorkDir "esp") -RawPath $espImage -SizeMb $EspImageSizeMb)) {
        Write-Host "ESP image: $espImage ($EspImageSizeMb MB)"
        $checkedImage = $espImage

        # Under -UsbOnly the image is already attached over USB above; adding
        # it here too would present the same medium twice and let a fallback
        # to SATA hide the very thing being tested.
        if (-not $UsbOnly) {
            $qemuArgs += @("-drive", "format=raw,cache=unsafe,file=esp.img")
        }

        if ($NoPs2 -or $Usb) {
            Copy-Item -LiteralPath $espImage `
                      -Destination (Join-Path $qemuWorkDir "usbstick.img") -Force
        }
    }
    else {
        $qemuArgs += @("-drive", "format=raw,file=fat:rw:esp")
    }

    if ($TraceFaults) {
        # -no-shutdown together with -no-reboot: a triple fault then parks the
        # machine instead of vanishing, so the log is complete rather than cut
        # off wherever the reset happened.
        $qemuArgs += @(
            "-no-shutdown",
            "-d", "int,cpu_reset,guest_errors",
            "-D", "qemu-debug.log")
        Write-Host "Fault tracing on: $qemuWorkDir\qemu-debug.log"
    }

    # The exact command line, in the log. Reconstructing it from the switches
    # is guesswork, and guessing about what QEMU actually received is what
    # made a display option look applied when it was not.
    Write-Output "QEMU: $QemuExe $($qemuArgs -join ' ')"

    & $QemuExe @qemuArgs

    if ($LASTEXITCODE -ne 0) {
        throw "QEMU exited with code $LASTEXITCODE"
    }

    # The volume the guest wrote, checked from outside (step208): fsck.fat
    # -n on the image. A spoiled volume fails the run even when every
    # program in it passed — the writer and the reader share their mistakes.
    # Only for a real image: VVFAT has no on-disk FAT to check.
    if ($checkedImage) {
        . (Join-Path $repoRoot "tools\Test-FatImage.ps1")
        $fsckLog = Join-Path $repoRoot "last_fsck.log"
        $clean = Test-FatImage -ImagePath $checkedImage -LogPath $fsckLog
        if ($null -eq $clean) {
            Write-Host "[fsck] skipped: no fsck.fat (dosfstools) on the host or in WSL"
        }
        elseif ($clean) {
            Write-Host "[fsck] clean -> $fsckLog"
        }
        else {
            Write-Host "[fsck] THE VOLUME HAS PROBLEMS -> $fsckLog"
            Get-Content -LiteralPath $fsckLog | Select-Object -Last 20 | ForEach-Object { Write-Host "  $_" }
            throw "fsck.fat found problems on $checkedImage"
        }
    }
}
finally {
    Pop-Location
    [Console]::OutputEncoding = $savedOutputEncoding
    [Console]::InputEncoding = $savedInputEncoding
    if ($windowTitleSet) {
        try {
			Start-Sleep -Milliseconds 1000
            $Host.UI.RawUI.WindowTitle = $originalWindowTitle
        }
        catch {
        }
    }
}
