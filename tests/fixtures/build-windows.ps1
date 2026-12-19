# Makes disks with deleted files as Windows itself leaves them: NTFS with packed files, links and the recycle bin, FAT32 with more than 65,536 clusters, exFAT beside a partition
# that was deleted. Works on virtual disks (diskpart), so only on a throw-away Windows runner of GitHub (.github/workflows/fixtures.yml, set "windows") – never on a PC somebody uses.
# The set "formatted": disks with files that Windows then formatted (the quick way). The set "bitlocker": encrypted ones, with their keys; it needs a Windows that has BitLocker (no server). "bitlocker-large" has disks that are encrypted as a whole, or just being encrypted: too large to keep, .github/workflows/crypt-check.yml reads them at once.
#   pwsh tests/fixtures/build-windows.ps1 <folder> [windows | formatted | bitlocker | bitlocker-large]
param([Parameter(Mandatory)][string]$Target, [string]$Set = 'windows')

$ErrorActionPreference = 'Stop'
if (-not $env:GITHUB_ACTIONS) { throw 'This script changes the disks of the computer: it only runs on GitHub.' }
$Target = (New-Item -ItemType Directory -Force $Target).FullName
$work = (New-Item -ItemType Directory -Force (Join-Path $env:RUNNER_TEMP 'vhd')).FullName
$drive = 'R:'
fsutil behavior set DisableDeleteNotify NTFS 1 | Out-Null

function Invoke-Diskpart([string[]]$Lines) {
    $script = Join-Path $work 'diskpart.txt'
    $Lines | Set-Content -Encoding ascii $script
    $output = diskpart /s $script
    $output | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "diskpart: $LASTEXITCODE" }
}

function Write-Random([string]$Path, [int]$Size) {
    $bytes = [byte[]]::new($Size)
    [Random]::new($Size).NextBytes($bytes)
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    [IO.File]::WriteAllBytes($Path, $bytes)
}

function Write-Text([string]$Path, [int]$Lines) {
    $text = [Text.StringBuilder]::new()
    for ($line = 1; $line -le $Lines; $line++) { [void]$text.Append($line).Append(' Zeile mit etwas Text ').Append($line * 7).Append("`r`n") }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    [IO.File]::WriteAllText($Path, $text.ToString())
}

# Calls as in a program: LZX treats the bytes behind E8 in its own way.
function Write-Calls([string]$Path, [int]$Count) {
    $stream = [IO.MemoryStream]::new()
    for ($index = 0; $index -lt $Count; $index++) {
        $stream.WriteByte(0xE8)
        $stream.Write([BitConverter]::GetBytes([int](($index % 50) * 4096 - $stream.Position)))
        $stream.Write([Text.Encoding]::ASCII.GetBytes("push $($index % 13); ret;"))
    }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    [IO.File]::WriteAllBytes($Path, $stream.ToArray())
}

# Two files that grow in turns lie in pieces.
function Write-Pieces([string]$One, [string]$Two) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($One)) | Out-Null
    $random = [Random]::new(5)
    for ($round = 0; $round -lt 12; $round++) {
        foreach ($file in @(@($One, 60000), @($Two, 30000))) {
            $bytes = [byte[]]::new($file[1])
            $random.NextBytes($bytes)
            $stream = [IO.FileStream]::new($file[0], [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::None, 4096, [IO.FileOptions]::WriteThrough)
            $stream.Write($bytes)
            $stream.Flush($true)
            $stream.Dispose()
        }
    }
}

function Get-Entry([string]$Volume, [string]$Path, [string]$Name) {
    $info = [IO.FileInfo]::new($Path)
    [ordered]@{
        volume = $Volume; name = $Name; size = $info.Length; time = [DateTimeOffset]::new($info.LastWriteTimeUtc).ToUnixTimeSeconds()
        sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
    }
}

function Get-Files([string]$Volume) {
    $options = [IO.EnumerationOptions]::new()
    $options.RecurseSubdirectories = $true
    $options.AttributesToSkip = [IO.FileAttributes]0
    $options.IgnoreInaccessible = $true
    foreach ($path in [IO.Directory]::EnumerateFiles("$drive\", '*', $options)) {
        $name = $path.Substring(3).Replace('\', '/')
        if ($name -notmatch '^(System Volume Information|\$RECYCLE\.BIN)/' -and $name -notmatch '^Verknuepft/' -and -not ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint -and (Get-Item -Force -LiteralPath $path).LinkType -eq 'SymbolicLink')) {
            Get-Entry $Volume $path $name
        }
    }
}

# The usual files; those that are deleted later are in $deleted.
$deleted = 'Fotos/Urlaub/bild1.bin', 'Fotos/Urlaub/Ein langer Dateiname mit Umlauten äöü und Leerzeichen.txt', 'Dokumente/brief.txt', 'Dokumente/leer.txt', 'gross.txt', 'Fotos/stueckweise.bin',
    'Alt/liste.txt', 'Alt/Unterordner/Tief/daten.bin'
function Write-Files {
    Write-Text "$drive\bleibt.txt" 3
    Write-Random "$drive\Fotos\Urlaub\bild1.bin" 300000
    Write-Text "$drive\Fotos\Urlaub\Ein langer Dateiname mit Umlauten äöü und Leerzeichen.txt" 1
    Write-Text "$drive\Dokumente\brief.txt" 900
    [IO.File]::WriteAllBytes("$drive\Dokumente\leer.txt", [byte[]]::new(0))
    Write-Text "$drive\gross.txt" 60000
    Write-Text "$drive\Alt\liste.txt" 3000
    Write-Random "$drive\Alt\Unterordner\Tief\daten.bin" 100000
    Write-Pieces "$drive\Fotos\stueckweise.bin" "$drive\Fotos\bleibt auch.bin"
}

function Remove-Files {
    foreach ($name in $deleted | Where-Object { $_ -notlike 'Alt/*' }) { [IO.File]::Delete("$drive\$($name.Replace('/', '\'))") }
    [IO.Directory]::Delete("$drive\Alt", $true)
}

function Save-Disk([string]$Name, [object[]]$Files, [hashtable]$Reports) {
    Invoke-Diskpart "select vdisk file=$work\$Name.vhd", 'detach vdisk'
    $folder = (New-Item -ItemType Directory -Force (Join-Path $Target $Name)).FullName
    $source = [IO.File]::OpenRead("$work\$Name.vhd")
    $packed = [IO.Compression.GZipStream]::new([IO.File]::Create("$folder\0.img.gz"), [IO.Compression.CompressionLevel]::Fastest)
    $rest = $source.Length - 512 # the last sector describes the virtual disk
    $buffer = [byte[]]::new(1MB)
    while ($rest -gt 0) {
        $count = $source.Read($buffer, 0, [int][Math]::Min($rest, $buffer.Length))
        $packed.Write($buffer, 0, $count)
        $rest -= $count
    }
    $packed.Dispose()
    $source.Dispose()
    [ordered]@{
        array = $Name; kernel = [Environment]::OSVersion.VersionString; partitions = @(); members = @([ordered]@{ file = '0.img.gz'; serial = ''; memberships = @() }); files = @($Files); reports = $Reports
    } | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8NoBOM "$folder\expected.json"
}

# ---- Formatted over ----------------------------------------------------------------------------------------------------------------------------

# A picture that differs with its number.
function Write-Picture([string]$Path, [int]$Number) {
    $picture = [Drawing.Bitmap]::new(160, 120)
    for ($y = 0; $y -lt 120; $y++) { for ($x = 0; $x -lt 160; $x++) { $picture.SetPixel($x, $y, [Drawing.Color]::FromArgb(($x * 3 + $Number * 11 + $x * $y) % 256, ($y * 2 + $Number * 7) % 256, ($x + $y * 5 + $Number) % 256)) } }
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path)) | Out-Null
    $picture.Save($Path, [Drawing.Imaging.ImageFormat]::Jpeg)
    $picture.Dispose()
}

if ($Set -eq 'formatted') {
    Add-Type -AssemblyName System.Drawing.Common -ErrorAction SilentlyContinue
    Add-Type -AssemblyName System.Drawing -ErrorAction SilentlyContinue
    foreach ($kind in 'ntfs', 'fat32', 'exfat') {
        $size = if ($kind -eq 'ntfs') { 400 } else { 160 }
        Invoke-Diskpart "create vdisk file=$work\win-formatted-$kind.vhd maximum=$size type=fixed", 'attach vdisk', 'convert mbr', 'create partition primary', "format fs=$kind label=alt quick", 'assign letter=R'
        Write-Files
        1..330 | ForEach-Object { Write-Text "$drive\Viele\Datei mit einem langen Namen $_.txt" 1 }
        1..40 | ForEach-Object { Write-Picture ("$drive\DCIM\100KAMERA\IMG_{0:0000}.JPG" -f $_) $_ }
        if ($kind -eq 'ntfs') {
            Write-Text "$drive\Komprimiert\liste.txt" 30000
            compact /c "$drive\Komprimiert\liste.txt" | Write-Host
        }
        Write-VolumeCache R
        $files = @(Get-Files 'before')
        Format-Volume -DriveLetter R -FileSystem $kind.ToUpperInvariant() -NewFileSystemLabel neu -Force | Out-String | Write-Host
        Write-Text "$drive\neu.txt" 3
        Write-VolumeCache R
        $files += @(Get-Files 'live')
        $reports = @{}
        if ($kind -eq 'ntfs') { $reports.fsutil = (fsutil fsinfo ntfsinfo R: | Out-String) }
        Save-Disk "win-formatted-$kind" $files $reports
    }
    Get-ChildItem -Recurse -File $Target | Format-Table FullName, Length | Out-String | Write-Host
    return
}

# ---- BitLocker -----------------------------------------------------------------------------------------------------------------------------

if ($Set -like 'bitlocker*') {
    $password = 'Ein Passwort mit Ümlaut 7'
    $secret = ConvertTo-SecureString $password -AsPlainText -Force
    $system = (Get-CimInstance Win32_OperatingSystem).Caption
    Write-Host $system
    if (-not (Get-Command Enable-BitLocker -ErrorAction SilentlyContinue) -or (Get-Command Get-WindowsFeature -ErrorAction SilentlyContinue)) {
        Install-WindowsFeature BitLocker -IncludeAllSubFeature -IncludeManagementTools | Out-String | Write-Host
    }
    Set-ItemProperty -Path (New-Item -Force 'HKLM:\SOFTWARE\Policies\Microsoft\FVE').PSPath -Name UseAdvancedStartup -Value 1

    function New-Locked([string]$Name, [string]$FileSystem, [int]$Size, [string]$Method, [switch]$UsedOnly) {
        Invoke-Diskpart "create vdisk file=$work\$Name.vhd maximum=$Size type=fixed", 'attach vdisk', 'convert gpt', 'create partition primary', "format fs=$FileSystem label=geheim quick", 'assign letter=R'
        Write-Text "$drive\Dokumente\brief.txt" 900
        Write-Text "$drive\Größe\Übung.txt" 3
        Write-Random "$drive\Fotos\bild1.bin" 60000
        if (-not $UsedOnly) { Write-Text "$drive\gross.txt" 60000 }
        if ($FileSystem -eq 'ntfs') { chkdsk $drive /L:2048 | Select-Object -Last 3 | Write-Host }
        Write-VolumeCache R
        Enable-BitLocker -MountPoint $drive -EncryptionMethod $Method -UsedSpaceOnly:$UsedOnly -RecoveryPasswordProtector -WarningAction SilentlyContinue | Out-Null
        Add-BitLockerKeyProtector -MountPoint $drive -PasswordProtector -Password $secret | Out-Null
        $keys = (New-Item -ItemType Directory -Force (Join-Path $work "$Name-keys")).FullName
        Add-BitLockerKeyProtector -MountPoint $drive -StartupKeyProtector -StartupKeyPath $keys -ErrorAction Continue | Out-Null
    }

    function Wait-Encryption {
        while ((Get-BitLockerVolume -MountPoint $drive).VolumeStatus -eq 'EncryptionInProgress') { Start-Sleep -Milliseconds 300 }
        Get-BitLockerVolume -MountPoint $drive | Format-List VolumeStatus, EncryptionMethod, EncryptionPercentage, KeyProtector | Out-String | Write-Host
    }

    function Save-Locked([string]$Name) {
        Write-VolumeCache R
        $files = @(Get-Files 'geheim')
        $volume = Get-BitLockerVolume -MountPoint $drive
        $recovery = $volume.KeyProtector | Where-Object KeyProtectorType -eq 'RecoveryPassword'
        $reports = @{ system = $system; password = $password; recovery = $recovery.RecoveryPassword; recoveryId = $recovery.KeyProtectorId; status = "$($volume.VolumeStatus) $($volume.EncryptionPercentage) $($volume.EncryptionMethod)" }
        $file = Get-ChildItem -Force (Join-Path $work "$Name-keys") -Filter *.BEK | Select-Object -First 1
        if ($file) { $reports.startupKey = [Convert]::ToBase64String([IO.File]::ReadAllBytes($file.FullName)) }
        Save-Disk $Name $files $reports
    }

    if ($Set -eq 'bitlocker-large') {
        New-Locked 'bl-whole' ntfs 200 XtsAes256
        Wait-Encryption
        Save-Locked 'bl-whole'

        # stopped in the middle: the rest is not encrypted yet
        New-Locked 'bl-paused' ntfs 4000 XtsAes128
        Start-Sleep -Milliseconds 1500
        manage-bde -pause $drive | Write-Host
        Get-BitLockerVolume -MountPoint $drive | Format-List VolumeStatus, EncryptionPercentage | Out-String | Write-Host
        Write-Text "$drive\danach.txt" 9000 # what is written now is encrypted, wherever it lies
        Write-Random "$drive\Fotos\bild2.bin" 30000
        Save-Locked 'bl-paused'
        Get-ChildItem -Recurse -File $Target | Format-Table FullName, Length | Out-String | Write-Host
        return
    }

    New-Locked 'bl-xts128' ntfs 70 XtsAes128 -UsedOnly
    Wait-Encryption
    Write-Text "$drive\danach.txt" 50
    Save-Locked 'bl-xts128'

    New-Locked 'bl-xts256' exfat 70 XtsAes256 -UsedOnly
    Wait-Encryption
    Save-Locked 'bl-xts256'

    New-Locked 'bl-cbc256' fat32 70 Aes256 -UsedOnly
    Wait-Encryption
    Save-Locked 'bl-cbc256'

    New-Locked 'bl-cbc128' exfat 70 Aes128 -UsedOnly
    Wait-Encryption
    manage-bde -protectors -disable $drive | Write-Host # the key lies open on the disk now
    Save-Locked 'bl-cbc128'
    Get-ChildItem -Recurse -File $Target | Format-Table FullName, Length | Out-String | Write-Host
    return
}

# ---- NTFS --------------------------------------------------------------------------------------------------------------------------------

Invoke-Diskpart "create vdisk file=$work\win-ntfs.vhd maximum=200 type=fixed", 'attach vdisk', 'convert gpt', 'create partition primary', 'format fs=ntfs label=windows quick', 'assign letter=R'
Write-Files
fltmc attach Wof $drive | Write-Host # the filter that packs files is not on every drive
foreach ($kind in 'lzx', 'xpress4k', 'xpress8k', 'xpress16k') {
    foreach ($place in 'Gepackt', 'GepacktWeg') {
        Write-Text "$drive\$place\$kind.txt" 4000
        Write-Calls "$drive\$place\$kind.bin" 9000
        compact /c /exe:$kind "$drive\$place\$kind.txt" "$drive\$place\$kind.bin" | Write-Host
    }
}
Write-Text "$drive\Komprimiert\liste.txt" 30000
Write-Random "$drive\Komprimiert\zufall.bin" 200000
Write-Text "$drive\Komprimiert\weg.txt" 30000
compact /c "$drive\Komprimiert\liste.txt" "$drive\Komprimiert\zufall.bin" "$drive\Komprimiert\weg.txt" | Write-Host
# holes in a file, and one that was made longer without writing to it
[IO.File]::WriteAllBytes("$drive\loechrig.bin", [byte[]]::new(0))
fsutil sparse setflag "$drive\loechrig.bin" | Write-Host
$stream = [IO.File]::OpenWrite("$drive\loechrig.bin")
foreach ($place in 0, 3000000, 9000001) { $stream.Position = $place; $stream.Write([Text.Encoding]::ASCII.GetBytes("at $place")) }
$stream.Dispose()
$stream = [IO.File]::OpenWrite("$drive\verlaengert.bin")
$stream.Write([Text.Encoding]::ASCII.GetBytes('only the beginning'))
$stream.SetLength(500000)
$stream.Dispose()
1..700 | ForEach-Object { Write-Text "$drive\Viele\Datei mit einem langen Namen $_.txt" 1 }
cmd /c mklink /J "$drive\Verknuepft" "$drive\Fotos" | Write-Host
cmd /c mklink "$drive\link.txt" "Dokumente\brief.txt" | Write-Host
cmd /c mklink /H "$drive\Dokumente\zweiter Name.txt" "$drive\bleibt.txt" | Write-Host
Write-Text "$drive\Papier\im Papierkorb.txt" 2000
Write-Random "$drive\Papier\Ordner\darin.bin" 5000
Write-VolumeCache R
$names = $deleted + @('Komprimiert/weg.txt') + @('lzx', 'xpress4k', 'xpress8k', 'xpress16k' | ForEach-Object { "GepacktWeg/$_.txt"; "GepacktWeg/$_.bin" })
$files = @($names | ForEach-Object { Get-Entry 'deleted' "$drive\$($_.Replace('/', '\'))" $_ })
$bin = @('Papier/im Papierkorb.txt', 'Papier/Ordner/darin.bin' | ForEach-Object { Get-Entry 'bin' "$drive\$($_.Replace('/', '\'))" $_ })

# the recycle bin needs the shell; it must not wait for an answer
$job = Start-Job {
    Add-Type -AssemblyName Microsoft.VisualBasic
    [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile('R:\Papier\im Papierkorb.txt', 'OnlyErrorDialogs', 'SendToRecycleBin')
    [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory('R:\Papier\Ordner', 'OnlyErrorDialogs', 'SendToRecycleBin')
}
Wait-Job $job -Timeout 60 | Out-Null
Receive-Job $job -ErrorAction Continue | Write-Host
Get-ChildItem -Recurse -Force 'R:\$RECYCLE.BIN' | Format-Table FullName, Length | Out-String | Write-Host
if (Test-Path "$drive\Papier\im Papierkorb.txt") { $bin = @(); Write-Host 'The recycle bin did not take the files.' }
Remove-Files
[IO.Directory]::Delete("$drive\GepacktWeg", $true)
[IO.File]::Delete("$drive\Komprimiert\weg.txt")
Write-VolumeCache R
$files += $bin + @(Get-Files 'live')
Save-Disk 'win-ntfs' $files @{ fsutil = (fsutil fsinfo ntfsinfo R: | Out-String) }

# ---- FAT32 -------------------------------------------------------------------------------------------------------------------------------

Invoke-Diskpart "create vdisk file=$work\win-fat32.vhd maximum=300 type=fixed", 'attach vdisk', 'convert mbr', 'create partition primary', 'format fs=fat32 unit=1024 label=STICK quick', 'assign letter=R'
# more than 65,536 clusters in front of the files: their numbers need the upper half
$stream = [IO.File]::Create("$drive\voll.bin")
$stream.Write([byte[]]::new(80MB))
$stream.Dispose()
Write-Files
Write-VolumeCache R
$files = @($deleted | ForEach-Object { Get-Entry 'deleted' "$drive\$($_.Replace('/', '\'))" $_ })
Remove-Files
Write-VolumeCache R
$files += @(Get-Files 'live')
Save-Disk 'win-fat32' $files @{}

# ---- exFAT, and a partition that is deleted ------------------------------------------------------------------------------------------------

Invoke-Diskpart "create vdisk file=$work\win-exfat.vhd maximum=200 type=fixed", 'attach vdisk', 'convert mbr', 'create partition primary size=100', 'format fs=exfat label=karte quick', 'assign letter=R',
    'create partition primary', 'format fs=ntfs label=verloren quick', 'assign letter=S'
Write-Files
Write-Text 'S:\verloren.txt' 5000
Write-VolumeCache R
Write-VolumeCache S
$files = @($deleted | ForEach-Object { Get-Entry 'deleted' "$drive\$($_.Replace('/', '\'))" $_ })
$files += Get-Entry 'verloren' 'S:\verloren.txt' 'verloren.txt'
Remove-Files
Write-VolumeCache R
$files += @(Get-Files 'live')
Invoke-Diskpart "select vdisk file=$work\win-exfat.vhd", 'select partition 2', 'delete partition override'
Save-Disk 'win-exfat' $files @{}
Get-ChildItem -Recurse -File $Target | Format-Table FullName, Length | Out-String | Write-Host
