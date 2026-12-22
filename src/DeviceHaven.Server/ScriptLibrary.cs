namespace DeviceHaven.Server;

/// <summary>
/// Ready-made PowerShell for everyday fixes and checks. Written for Windows PowerShell 5.1 running
/// as SYSTEM with nobody to answer questions. <see cref="LibraryScript.Changes"/> marks the ones
/// that change something; the rest only look. <see cref="LibraryScript.Quick"/> ones finish in
/// seconds (the build runs those for real on Windows).
/// </summary>
public sealed record LibraryScript(string Id, string Category, string Title, string Description, string Body,
    int TimeoutSeconds = 300, bool Changes = false, bool NeedsRestart = false, bool Quick = false);

public static class ScriptLibrary
{
    public static readonly IReadOnlyList<LibraryScript> Items =
    [
        // ---------- Clean-up ----------
        new("clean-temp", "Clean-up", "Clear temporary files",
            "Deletes temporary files older than 7 days for Windows and every user, and says how much space came back.", """
            $cutoff = (Get-Date).AddDays(-7)
            $folders = @("$env:SystemRoot\Temp") + (Get-ChildItem "$env:SystemDrive\Users" -Directory -ErrorAction SilentlyContinue | ForEach-Object { Join-Path $_.FullName 'AppData\Local\Temp' })
            $freed = 0; $count = 0
            foreach ($folder in $folders) {
                if (-not (Test-Path $folder)) { continue }
                Get-ChildItem $folder -Recurse -Force -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -lt $cutoff } | ForEach-Object {
                    $size = $_.Length
                    try { Remove-Item $_.FullName -Force -ErrorAction Stop; $freed += $size; $count++ } catch { }
                }
            }
            "Deleted {0:N0} files, {1:N0} MB freed." -f $count, ($freed / 1MB)
            """, 900, Changes: true),

        new("empty-recycle-bins", "Clean-up", "Empty every Recycle Bin",
            "Empties the Recycle Bin for every user on every drive.", """
            $total = 0
            foreach ($drive in Get-PSDrive -PSProvider FileSystem | Where-Object { $_.Root -and (Test-Path (Join-Path $_.Root '$Recycle.Bin')) }) {
                $bin = Join-Path $drive.Root '$Recycle.Bin'
                $size = (Get-ChildItem $bin -Recurse -Force -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
                Get-ChildItem $bin -Force -ErrorAction SilentlyContinue | ForEach-Object {
                    Get-ChildItem $_.FullName -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
                }
                $total += [long]$size
            }
            "Emptied {0:N0} MB from the Recycle Bins." -f ($total / 1MB)
            """, 600, Changes: true),

        new("clear-update-cache", "Clean-up", "Clear the Windows Update download cache",
            "Stops Windows Update for a moment, deletes downloaded update files, and starts it again. Safe: Windows downloads what it still needs.", """
            $folder = "$env:SystemRoot\SoftwareDistribution\Download"
            $before = (Get-ChildItem $folder -Recurse -Force -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
            Stop-Service wuauserv, bits -Force -ErrorAction SilentlyContinue
            Get-ChildItem $folder -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
            Start-Service bits, wuauserv -ErrorAction SilentlyContinue
            "Cleared {0:N0} MB of downloaded updates." -f ($before / 1MB)
            """, 600, Changes: true),

        new("component-cleanup", "Clean-up", "Clean up old Windows components",
            "Removes superseded versions of Windows components (DISM component clean-up). Takes a while; frees space after big updates.", """
            Dism.exe /Online /Cleanup-Image /StartComponentCleanup /NoRestart
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            """, 3600, Changes: true),

        new("clear-browser-caches", "Clean-up", "Clear Chrome and Edge caches",
            "Deletes Chrome and Edge's cached web files for every user. Sign-ins, bookmarks and passwords stay. Files in use by an open browser are skipped.", """
            $freed = 0
            foreach ($user in Get-ChildItem "$env:SystemDrive\Users" -Directory -ErrorAction SilentlyContinue) {
                foreach ($browser in 'Google\Chrome', 'Microsoft\Edge') {
                    $root = Join-Path $user.FullName "AppData\Local\$browser\User Data"
                    if (-not (Test-Path $root)) { continue }
                    foreach ($browserProfile in Get-ChildItem $root -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq 'Default' -or $_.Name -like 'Profile *' }) {
                        foreach ($cache in 'Cache\Cache_Data', 'Code Cache', 'GPUCache') {
                            $path = Join-Path $browserProfile.FullName $cache
                            if (-not (Test-Path $path)) { continue }
                            Get-ChildItem $path -Recurse -Force -File -ErrorAction SilentlyContinue | ForEach-Object {
                                $size = $_.Length
                                try { Remove-Item $_.FullName -Force -ErrorAction Stop; $freed += $size } catch { }
                            }
                        }
                    }
                }
            }
            "Freed {0:N0} MB of browser cache." -f ($freed / 1MB)
            """, 900, Changes: true),

        new("make-room", "Clean-up", "Make room for updates",
            "Frees space without touching anyone's files: temporary files older than 7 days, downloaded updates, crash reports and old Windows components. Then says what's free and the biggest folders in Users.", """
            $drive = Get-PSDrive ($env:SystemDrive.TrimEnd(':'))
            $before = $drive.Free
            $cutoff = (Get-Date).AddDays(-7)
            $temp = @("$env:SystemRoot\Temp") + (Get-ChildItem "$env:SystemDrive\Users" -Directory -ErrorAction SilentlyContinue | ForEach-Object { Join-Path $_.FullName 'AppData\Local\Temp' })
            foreach ($folder in $temp | Where-Object { Test-Path $_ }) {
                Get-ChildItem $folder -Recurse -Force -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -lt $cutoff } | Remove-Item -Force -ErrorAction SilentlyContinue
            }
            Stop-Service wuauserv, bits -Force -ErrorAction SilentlyContinue
            Get-ChildItem "$env:SystemRoot\SoftwareDistribution\Download" -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
            Start-Service bits, wuauserv -ErrorAction SilentlyContinue
            foreach ($folder in "$env:ProgramData\Microsoft\Windows\WER\ReportArchive", "$env:ProgramData\Microsoft\Windows\WER\ReportQueue") {
                Get-ChildItem $folder -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
            }
            if (Get-Command Delete-DeliveryOptimizationCache -ErrorAction SilentlyContinue) { Delete-DeliveryOptimizationCache -Force -ErrorAction SilentlyContinue | Out-Null }
            Dism.exe /Online /Cleanup-Image /StartComponentCleanup /NoRestart /Quiet | Out-Null
            $after = (Get-PSDrive ($env:SystemDrive.TrimEnd(':'))).Free
            "Freed {0:N1} GB. {1:N1} GB is free on {2} now." -f ([Math]::Max(0, $after - $before) / 1GB), ($after / 1GB), $env:SystemDrive
            'Biggest folders in Users (nothing there was deleted):'
            Get-ChildItem "$env:SystemDrive\Users\*\*" -Directory -Force -ErrorAction SilentlyContinue | Where-Object { -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } | ForEach-Object {
                [pscustomobject]@{ GB = [Math]::Round((Get-ChildItem $_.FullName -Recurse -Force -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum / 1GB, 1); Folder = $_.FullName }
            } | Sort-Object GB -Descending | Select-Object -First 5 | Format-Table -AutoSize | Out-String -Width 200
            """, 3600, Changes: true),

        // ---------- Windows Update ----------
        new("reset-windows-update", "Windows Update", "Reset Windows Update",
            "The classic fix for updates that keep failing: stops the update services, renames the SoftwareDistribution and catroot2 folders, and starts them again.", """
            $services = 'wuauserv', 'cryptSvc', 'bits', 'msiserver'
            Stop-Service $services -Force -ErrorAction SilentlyContinue
            foreach ($folder in "$env:SystemRoot\SoftwareDistribution", "$env:SystemRoot\System32\catroot2") {
                if (Test-Path "$folder.old") { Remove-Item "$folder.old" -Recurse -Force -ErrorAction SilentlyContinue }
                if (Test-Path $folder) { Rename-Item $folder "$folder.old" -ErrorAction Continue }
            }
            Start-Service $services -ErrorAction SilentlyContinue
            Get-Service $services | Format-Table Name, Status -AutoSize | Out-String -Width 200
            'Windows Update was reset. Run "Look for updates" on this PC next.'
            """, 600, Changes: true),

        new("update-history", "Windows Update", "Recent update history",
            "The last 25 updates Windows installed (or tried to), with the result of each.", """
            $session = New-Object -ComObject Microsoft.Update.Session
            $searcher = $session.CreateUpdateSearcher()
            $count = $searcher.GetTotalHistoryCount()
            $results = @{ 1 = 'In progress'; 2 = 'Succeeded'; 3 = 'Succeeded with errors'; 4 = 'Failed'; 5 = 'Aborted' }
            $history = @()
            if ($count -gt 0) {
                try { $history = @($searcher.QueryHistory(0, [Math]::Min(25, $count))) }
                catch { $history = @() }   # Windows Update's history can be shorter than its count says
            }
            if ($history.Count -eq 0) {
                'Windows Update has no history here. Installed updates, from Windows:'
                Get-HotFix | Sort-Object InstalledOn -Descending | Select-Object -First 25 HotFixID, Description, InstalledOn | Format-Table -AutoSize | Out-String -Width 200
                return
            }
            $history | Where-Object { $_.Title } | ForEach-Object {
                [pscustomobject]@{ Date = $_.Date.ToLocalTime().ToString('yyyy-MM-dd HH:mm'); Result = $results[[int]$_.ResultCode]; Update = $_.Title }
            } | Format-Table -AutoSize -Wrap | Out-String -Width 200
            """, 120, Quick: true),

        new("pending-restart", "Windows Update", "Why does this PC need a restart?",
            "Checks every place Windows records that a restart is waiting, and lists the reasons.", """
            $reasons = @()
            if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { $reasons += 'Windows components (servicing) are waiting' }
            if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { $reasons += 'Windows Update installed updates' }
            $rename = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue).PendingFileRenameOperations
            if ($rename) { $reasons += "Files are waiting to be replaced ($([Math]::Ceiling(@($rename).Count / 2)) of them)" }
            $active = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ActiveComputerName').ComputerName
            $pending = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName').ComputerName
            if ($active -ne $pending) { $reasons += "The PC's name changes to $pending" }
            if ($reasons.Count -eq 0) { 'No restart is waiting.' } else { 'A restart is waiting:'; $reasons | ForEach-Object { " - $_" } }
            """, 60, Quick: true),

        // ---------- Network ----------
        new("network-info", "Network", "Network settings",
            "IP addresses, gateway, DNS servers and adapter details.", """
            Get-NetIPConfiguration -Detailed -ErrorAction SilentlyContinue | Where-Object { $_.NetAdapter.Status -eq 'Up' } | ForEach-Object {
                [pscustomobject]@{
                    Adapter = $_.InterfaceAlias
                    Description = $_.InterfaceDescription
                    IPv4 = ($_.IPv4Address.IPAddress -join ', ')
                    Gateway = ($_.IPv4DefaultGateway.NextHop -join ', ')
                    DNS = ($_.DNSServer | Where-Object { $_.AddressFamily -eq 2 } | ForEach-Object { $_.ServerAddresses } | Select-Object -Unique) -join ', '
                    MAC = $_.NetAdapter.MacAddress
                    Speed = $_.NetAdapter.LinkSpeed
                }
            } | Format-List | Out-String -Width 200
            """, 60, Quick: true),

        new("test-internet", "Network", "Test the internet connection",
            "Checks the gateway, DNS and an HTTPS connection to Microsoft and Cloudflare, and says which step fails.", """
            $gateway = (Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Sort-Object RouteMetric | Select-Object -First 1).NextHop
            $rows = @()
            if ($gateway) { $rows += [pscustomobject]@{ Check = "Gateway $gateway answers"; Result = [bool](Test-Connection $gateway -Count 2 -Quiet) } }
            try { $ip = (Resolve-DnsName www.microsoft.com -Type A -ErrorAction Stop | Where-Object { $_.IPAddress } | Select-Object -First 1).IPAddress; $rows += [pscustomobject]@{ Check = 'DNS finds www.microsoft.com'; Result = "$ip" } }
            catch { $rows += [pscustomobject]@{ Check = 'DNS finds www.microsoft.com'; Result = 'Failed' } }
            foreach ($target in 'www.microsoft.com', '1.1.1.1') {
                $client = New-Object Net.Sockets.TcpClient
                try { $ok = $client.ConnectAsync($target, 443).Wait(5000) -and $client.Connected } catch { $ok = $false } finally { $client.Dispose() }
                $rows += [pscustomobject]@{ Check = "HTTPS to $target"; Result = $ok }
            }
            $rows | Format-Table -AutoSize | Out-String -Width 200
            """, 120, Quick: true),

        new("flush-dns", "Network", "Clear the DNS cache",
            "Forgets cached website addresses, so changed or blocked addresses are looked up again.", """
            Clear-DnsClientCache
            ipconfig /flushdns | Out-String
            'DNS cache cleared.'
            """, 60, Changes: true, Quick: true),

        new("renew-ip", "Network", "Renew the IP address",
            "Asks the router for the IP address again (without letting go of the current one first, so the PC stays connected).", """
            ipconfig /renew | Out-String
            """, 120, Changes: true),

        new("reset-network", "Network", "Reset the network stack",
            "Resets Winsock and TCP/IP settings to fix broken connections after bad VPN or security software. Takes effect after a restart.", """
            netsh winsock reset | Out-String
            netsh int ip reset | Out-String
            'Done. Restart the PC to finish.'
            """, 120, Changes: true, NeedsRestart: true),

        new("wifi-info", "Network", "Wi-Fi connection and saved networks",
            "The current Wi-Fi network, signal strength and speed, and the networks this PC remembers.", """
            if (-not (Get-Service WlanSvc -ErrorAction SilentlyContinue)) { 'This PC has no Wi-Fi.'; return }
            netsh wlan show interfaces | Out-String
            netsh wlan show profiles | Out-String
            """, 60, Quick: true),

        // ---------- Health ----------
        new("disk-health", "Health", "Drive health",
            "Each drive's health, wear, temperature and error counts, as the drive itself reports them.", """
            Get-PhysicalDisk | ForEach-Object {
                $r = $_ | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue
                [pscustomobject]@{
                    Drive = $_.FriendlyName; Type = $_.MediaType; SizeGB = [Math]::Round($_.Size / 1GB)
                    Health = $_.HealthStatus; Wear = $r.Wear; TempC = $r.Temperature
                    ReadErrors = $r.ReadErrorsUncorrected; PowerOnHours = $r.PowerOnHours
                }
            } | Format-Table -AutoSize | Out-String -Width 200
            """, 120, Quick: true),

        new("repair-system-files", "Health", "Repair Windows system files",
            "Runs DISM RestoreHealth, then System File Checker (sfc /scannow). The standard fix for odd Windows errors. Takes 15 to 45 minutes.", """
            'Step 1 of 2: DISM RestoreHealth'
            Dism.exe /Online /Cleanup-Image /RestoreHealth /NoRestart | Select-String -Pattern 'restore operation|error|completed' | ForEach-Object { $_.Line.Trim() }
            'Step 2 of 2: System File Checker'
            $out = (sfc.exe /scannow | Out-String) -replace "`0", ''
            ($out -split "`r?`n" | Where-Object { $_ -match 'Windows Resource Protection|found|repair' }) -join "`n"
            """, 3600, Changes: true),

        new("scan-disk", "Health", "Check the system drive for errors",
            "Scans the system drive's file system while Windows runs (nothing is changed; a repair needs a restart).", """
            $letter = $env:SystemDrive.TrimEnd(':')
            $result = Repair-Volume -DriveLetter $letter -Scan
            "Scan of $($env:SystemDrive): $result"
            if ($result -ne 'NoErrorsFound') { 'Errors were found. Run "chkdsk /f" and restart, or ask DeviceHaven support.' }
            """, 1800),

        new("battery-health", "Health", "Battery health",
            "How much charge the battery holds compared with when it was new, and its charge cycles.", """
            $design = Get-CimInstance -Namespace root\wmi -ClassName BatteryStaticData -ErrorAction SilentlyContinue
            $full = Get-CimInstance -Namespace root\wmi -ClassName BatteryFullChargedCapacity -ErrorAction SilentlyContinue
            $cycles = Get-CimInstance -Namespace root\wmi -ClassName BatteryCycleCount -ErrorAction SilentlyContinue
            if (-not $design) { 'This PC has no battery.'; return }
            $rows = for ($i = 0; $i -lt @($design).Count; $i++) {
                $d = @($design)[$i].DesignedCapacity; $f = @($full)[$i].FullChargedCapacity
                [pscustomobject]@{
                    Battery = $i + 1
                    'Holds now (Wh)' = [Math]::Round($f / 1000, 1)
                    'When new (Wh)' = [Math]::Round($d / 1000, 1)
                    Health = if ($d) { '{0:N0}%' -f (100 * $f / $d) } else { 'Unknown' }
                    Cycles = @($cycles)[$i].CycleCount
                }
            }
            $rows | Format-Table -AutoSize | Out-String -Width 200
            """, 60, Quick: true),

        new("recent-crashes", "Health", "Crashes and unexpected shutdowns",
            "Blue screens, power losses and app crashes in the last 30 days.", """
            $since = (Get-Date).AddDays(-30)
            'Unexpected shutdowns and blue screens:'
            Get-WinEvent -FilterHashtable @{ LogName = 'System'; Id = 41, 1001, 6008; StartTime = $since } -ErrorAction SilentlyContinue |
                Select-Object -First 20 @{ n = 'When'; e = { $_.TimeCreated.ToString('yyyy-MM-dd HH:mm') } }, Id, @{ n = 'What'; e = { ($_.Message -split "`n")[0] } } |
                Format-Table -AutoSize -Wrap | Out-String -Width 200
            'Programs that crashed most:'
            Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Id = 1000; StartTime = $since } -ErrorAction SilentlyContinue |
                ForEach-Object { $_.Properties[0].Value } | Group-Object | Sort-Object Count -Descending | Select-Object -First 10 Count, Name |
                Format-Table -AutoSize | Out-String -Width 200
            """, 120, Quick: true),

        new("restart-history", "Health", "Restart history",
            "The last 15 restarts and shutdowns: when, who or what asked for them, and why.", """
            Get-WinEvent -FilterHashtable @{ LogName = 'System'; Id = 1074 } -MaxEvents 15 -ErrorAction SilentlyContinue | ForEach-Object {
                [pscustomobject]@{ When = $_.TimeCreated.ToString('yyyy-MM-dd HH:mm'); By = $_.Properties[6].Value; Program = Split-Path $_.Properties[0].Value -Leaf; Reason = $_.Properties[2].Value; Type = $_.Properties[4].Value }
            } | Format-Table -AutoSize -Wrap | Out-String -Width 200
            $boot = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime
            "Last started: $($boot.ToString('yyyy-MM-dd HH:mm')) (up {0:N1} days)" -f ((Get-Date) - $boot).TotalDays
            """, 60, Quick: true),

        // ---------- Performance ----------
        new("top-processes", "Performance", "What's using the CPU and memory",
            "The 15 programs using the most CPU time and the most memory right now.", """
            $cores = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
            $first = @{}; Get-Process | ForEach-Object { $first[$_.Id] = $_.CPU }
            Start-Sleep -Seconds 3
            $usage = foreach ($p in Get-Process) {
                if ($first.ContainsKey($p.Id) -and $p.CPU -ne $null) { [pscustomobject]@{ Program = $p.ProcessName; 'CPU %' = [Math]::Round(($p.CPU - $first[$p.Id]) / 3 / $cores * 100, 1); 'Memory MB' = [Math]::Round($p.WorkingSet64 / 1MB) } }
            }
            'Busiest right now (CPU):'
            $usage | Sort-Object 'CPU %' -Descending | Select-Object -First 15 | Format-Table -AutoSize | Out-String -Width 200
            'Most memory:'
            $usage | Sort-Object 'Memory MB' -Descending | Select-Object -First 15 | Format-Table -AutoSize | Out-String -Width 200
            """, 60, Quick: true),

        new("startup-programs", "Performance", "Programs that start with Windows",
            "Everything set to start when someone signs in, from the registry and Startup folders.", """
            Get-CimInstance Win32_StartupCommand | Sort-Object User, Name |
                Select-Object Name, User, Location, @{ n = 'Command'; e = { if ($_.Command.Length -gt 90) { $_.Command.Substring(0, 90) + '…' } else { $_.Command } } } |
                Format-Table -AutoSize -Wrap | Out-String -Width 220
            """, 60, Quick: true),

        new("largest-folders", "Performance", "Biggest folders in Users",
            "The 20 biggest folders under each user's profile (two levels deep). Useful when the disk fills up.", """
            $rows = foreach ($user in Get-ChildItem "$env:SystemDrive\Users" -Directory -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name -notin 'All Users', 'Default User' }) {
                foreach ($folder in Get-ChildItem $user.FullName -Directory -Force -ErrorAction SilentlyContinue) {
                    if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
                    $size = (Get-ChildItem $folder.FullName -Recurse -Force -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
                    [pscustomobject]@{ Folder = $folder.FullName; 'Size GB' = [Math]::Round($size / 1GB, 2) }
                }
            }
            $rows | Sort-Object 'Size GB' -Descending | Select-Object -First 20 | Format-Table -AutoSize | Out-String -Width 200
            """, 1800),

        new("largest-files", "Performance", "Biggest files on the system drive",
            "Every file over 500 MB on the system drive, largest first.", """
            Get-ChildItem "$env:SystemDrive\" -Recurse -Force -File -ErrorAction SilentlyContinue |
                Where-Object { $_.Length -gt 500MB -and $_.FullName -notmatch '\\(pagefile|hiberfil|swapfile)\.sys$' } |
                Sort-Object Length -Descending | Select-Object -First 30 @{ n = 'Size GB'; e = { [Math]::Round($_.Length / 1GB, 2) } }, LastWriteTime, FullName |
                Format-Table -AutoSize -Wrap | Out-String -Width 220
            """, 1800),

        // ---------- Security ----------
        new("local-admins", "Security", "Who are the administrators?",
            "Every account in the local Administrators group.", """
            $group = [ADSI]"WinNT://$env:COMPUTERNAME/$((New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544').Translate([Security.Principal.NTAccount]).Value.Split('\')[1]),group"
            @($group.psbase.Invoke('Members')) | ForEach-Object {
                $path = $_.GetType().InvokeMember('ADsPath', 'GetProperty', $null, $_, $null)
                [pscustomobject]@{ Member = ($path -replace '^WinNT://', '' -replace '/', '\'); Class = $_.GetType().InvokeMember('Class', 'GetProperty', $null, $_, $null) }
            } | Format-Table -AutoSize | Out-String -Width 200
            """, 60, Quick: true),

        new("bitlocker-status", "Security", "BitLocker status",
            "Encryption on each drive: on or off, how far it's got, and how the key is protected.", """
            if (-not (Get-Command Get-BitLockerVolume -ErrorAction SilentlyContinue)) { 'BitLocker is not available on this edition of Windows.'; return }
            Get-BitLockerVolume -ErrorAction Stop | Select-Object MountPoint, VolumeStatus, ProtectionStatus, EncryptionPercentage,
                @{ n = 'Protectors'; e = { ($_.KeyProtector.KeyProtectorType | Select-Object -Unique) -join ', ' } } |
                Format-Table -AutoSize | Out-String -Width 200
            """, 60, Quick: true),

        new("firewall-status", "Security", "Firewall status",
            "Whether Windows Firewall is on for each network type, and what it does by default.", """
            Get-NetFirewallProfile | Select-Object Name, Enabled, DefaultInboundAction, DefaultOutboundAction, LogBlocked | Format-Table -AutoSize | Out-String -Width 200
            """, 60, Quick: true),

        new("recent-sign-ins", "Security", "Recent sign-ins",
            "The last 25 times someone signed in at the PC or by Remote Desktop.", """
            $types = @{ 2 = 'At the PC'; 10 = 'Remote Desktop'; 11 = 'At the PC (cached)' }
            Get-WinEvent -FilterHashtable @{ LogName = 'Security'; Id = 4624 } -MaxEvents 3000 -ErrorAction SilentlyContinue |
                Where-Object { $types.ContainsKey([int]$_.Properties[8].Value) -and $_.Properties[5].Value -notmatch '^(DWM|UMFD)-' } |
                Select-Object -First 25 @{ n = 'When'; e = { $_.TimeCreated.ToString('yyyy-MM-dd HH:mm') } },
                    @{ n = 'Account'; e = { "$($_.Properties[6].Value)\$($_.Properties[5].Value)" } },
                    @{ n = 'How'; e = { $types[[int]$_.Properties[8].Value] } }, @{ n = 'From'; e = { $_.Properties[18].Value } } |
                Format-Table -AutoSize | Out-String -Width 200
            """, 120, Quick: true),

        new("windows-activation", "Security", "Windows licence and activation",
            "The edition, whether Windows is activated, and the last characters of the product key.", """
            Get-CimInstance SoftwareLicensingProduct -Filter "PartialProductKey IS NOT NULL AND ApplicationID = '55c92734-d682-4d71-983e-d6ec3f16059f'" |
                Select-Object Name, @{ n = 'Status'; e = { @('Unlicensed', 'Licensed', 'Grace period', 'Grace period', 'Grace period', 'Notification', 'Grace period')[$_.LicenseStatus] } }, PartialProductKey |
                Format-List | Out-String -Width 200
            """, 120, Quick: true),

        new("group-policy-refresh", "Security", "Apply Group Policy now",
            "Runs gpupdate /force, so the group's settings and any domain policies apply straight away.", """
            gpupdate /force | Out-String
            """, 300, Changes: true),

        // ---------- Printing ----------
        new("restart-print-spooler", "Printing", "Fix stuck printing",
            "Stops the print spooler, clears stuck print jobs, and starts it again.", """
            Stop-Service Spooler -Force
            $jobs = Get-ChildItem "$env:SystemRoot\System32\spool\PRINTERS" -File -ErrorAction SilentlyContinue
            $jobs | Remove-Item -Force -ErrorAction SilentlyContinue
            Start-Service Spooler
            "Cleared $(@($jobs).Count) stuck files. The print spooler is $((Get-Service Spooler).Status.ToString().ToLower())."
            """, 120, Changes: true),

        new("list-printers", "Printing", "Printers on this PC",
            "Every printer, its driver and where it connects.", """
            $ports = @{}; Get-PrinterPort -ErrorAction SilentlyContinue | ForEach-Object { $ports[$_.Name] = $_.PrinterHostAddress }
            Get-Printer | Select-Object Name, DriverName, PortName, @{ n = 'Address'; e = { $ports[$_.PortName] } }, Shared, @{ n = 'Default'; e = { $_.Name -eq (Get-CimInstance Win32_Printer -Filter 'Default = TRUE').Name } } |
                Format-Table -AutoSize -Wrap | Out-String -Width 200
            """, 60, Quick: true),

        // ---------- Users and time ----------
        new("user-profiles", "Users", "User profiles",
            "Every user profile on the PC and when it was last used. Handy before cleaning up old accounts.", """
            Get-CimInstance Win32_UserProfile | Where-Object { -not $_.Special } | ForEach-Object {
                $sid = $_.SID
                $name = try { (New-Object Security.Principal.SecurityIdentifier $sid).Translate([Security.Principal.NTAccount]).Value } catch { $sid }
                [pscustomobject]@{ Account = $name; Folder = $_.LocalPath; 'Last used' = if ($_.LastUseTime) { $_.LastUseTime.ToString('yyyy-MM-dd') } else { 'Unknown' }; 'Signed in' = $_.Loaded }
            } | Sort-Object 'Last used' -Descending | Format-Table -AutoSize | Out-String -Width 200
            """, 60, Quick: true),

        new("time-sync", "Users", "Fix the clock",
            "Makes sure Windows Time is running and syncs the clock now.", """
            Set-Service W32Time -StartupType Automatic
            Start-Service W32Time -ErrorAction SilentlyContinue
            w32tm /resync /force | Out-String
            w32tm /query /status | Out-String
            """, 120, Changes: true),

        // ---------- Wake on LAN ----------
        new("wol-status", "Wake on LAN", "Wake on LAN status",
            "Shows whether this PC can be woken over the network: the BIOS setting (Dell and HP), the network adapter and Fast Startup.", """
            $maker = (Get-CimInstance Win32_ComputerSystem).Manufacturer
            "Maker: $maker"
            if ($maker -match 'Dell') {
                $attrs = Get-CimInstance -Namespace root\dcim\sysman\biosattributes -ClassName EnumerationAttribute -ErrorAction SilentlyContinue
                if ($attrs) {
                    foreach ($n in 'WakeOnLan', 'DeepSleepCtrl') { $a = $attrs | Where-Object AttributeName -eq $n; if ($a) { "BIOS $n = $($a.CurrentValue)" } }
                } else { 'BIOS: Dell BIOS WMI not available on this model (older than about 2018)' }
            } elseif ($maker -match 'HP|Hewlett') {
                $set = Get-CimInstance -Namespace root\HP\InstrumentedBIOS -ClassName HP_BIOSEnumeration -ErrorAction SilentlyContinue
                if ($set) {
                    foreach ($n in 'Wake On LAN', 'S4/S5 Max Power Savings', 'S5 Maximum Power Savings') { $s = $set | Where-Object Name -eq $n; if ($s) { "BIOS $n = $($s.CurrentValue)" } }
                } else { 'BIOS: HP BIOS WMI not available' }
            } else { 'BIOS: only Dell and HP can be read from Windows' }
            $wired = @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Where-Object { $_.MediaType -eq '802.3' })
            if (-not $wired) { 'Network: no wired adapter found' }
            foreach ($n in $wired) {
                $pm = Get-NetAdapterPowerManagement -Name $n.Name -ErrorAction SilentlyContinue
                "Network $($n.Name): magic packet wake = $(if ($pm) { $pm.WakeOnMagicPacket } else { 'unknown' })"
            }
            $hb = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Power' -ErrorAction SilentlyContinue).HiberbootEnabled
            "Fast Startup: $(if ($hb -eq 0) { 'off (good)' } else { 'on (can stop waking from shut down)' })"
            """, 60, Quick: true),

        new("wol-enable", "Wake on LAN", "Turn on Wake on LAN",
            "Turns on Wake on LAN in the BIOS (Dell and HP, no BIOS password), lets wired adapters wake the PC and turns off Fast Startup. BIOS changes apply after a restart.", """
            $maker = (Get-CimInstance Win32_ComputerSystem).Manufacturer
            $failed = $false
            if ($maker -match 'Dell') {
                $bai = Get-CimInstance -Namespace root\dcim\sysman\biosattributes -ClassName BIOSAttributeInterface -ErrorAction SilentlyContinue
                if (-not $bai) { 'BIOS: Dell BIOS WMI not available on this model; use Dell Command | Configure'; $failed = $true }
                else {
                    $names = @(Get-CimInstance -Namespace root\dcim\sysman\biosattributes -ClassName EnumerationAttribute -ErrorAction SilentlyContinue | ForEach-Object { $_.AttributeName })
                    foreach ($s in @(@('WakeOnLan', 'LanOnly'), @('DeepSleepCtrl', 'Disabled'))) {
                        if ($names -and $names -notcontains $s[0]) { "BIOS $($s[0]): not on this model, skipped"; continue }
                        $r = Invoke-CimMethod -InputObject $bai -MethodName SetAttribute -Arguments @{ SecType = [uint32]0; SecHndCount = [uint32]0; SecHandle = [byte[]]@(); AttributeName = $s[0]; AttributeValue = $s[1] } -ErrorAction SilentlyContinue
                        $code = if ($r) { $r.Status } else { 'no answer' }
                        $text = switch ("$code") { '0' { 'done' } '2' { 'not on this model' } '3' { 'BIOS password needed' } default { "failed ($code)" } }
                        "BIOS $($s[0]) = $($s[1]): $text"
                        if ("$code" -notin '0', '2') { $failed = $true }
                    }
                }
            } elseif ($maker -match 'HP|Hewlett') {
                $bios = Get-WmiObject -Namespace root\HP\InstrumentedBIOS -Class HP_BIOSSettingInterface -ErrorAction SilentlyContinue
                if (-not $bios) { 'BIOS: HP BIOS WMI not available'; $failed = $true }
                else {
                    $names = @(Get-WmiObject -Namespace root\HP\InstrumentedBIOS -Class HP_BIOSEnumeration | ForEach-Object { $_.Name })
                    foreach ($s in @(@('Wake On LAN', 'Boot to Hard Drive'), @('S4/S5 Max Power Savings', 'Disable'), @('S5 Maximum Power Savings', 'Disable'))) {
                        if ($names -notcontains $s[0]) { continue }
                        $code = $bios.SetBIOSSetting($s[0], $s[1], '').Return
                        $text = switch ("$code") { '0' { 'done' } '6' { 'BIOS password needed' } default { "failed ($code)" } }
                        "BIOS $($s[0]) = $($s[1]): $text"
                        if ("$code" -ne '0') { $failed = $true }
                    }
                }
            } else { "BIOS: skipped ($maker); turn Wake on LAN on in its BIOS setup" }
            foreach ($n in @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Where-Object { $_.MediaType -eq '802.3' })) {
                Set-NetAdapterPowerManagement -Name $n.Name -WakeOnMagicPacket Enabled -ErrorAction SilentlyContinue
                Set-NetAdapterAdvancedProperty -Name $n.Name -DisplayName 'Wake on Magic Packet' -DisplayValue 'Enabled' -ErrorAction SilentlyContinue
                $now = (Get-NetAdapterPowerManagement -Name $n.Name -ErrorAction SilentlyContinue).WakeOnMagicPacket
                if ("$now" -eq 'Enabled') { "Network $($n.Name): magic packet wake on" }
                else { "Network $($n.Name): magic packet wake is still $(if ($now) { $now } else { 'unknown' }); check the network driver"; $failed = $true }
            }
            Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Power' -Name HiberbootEnabled -Value 0 -Type DWord
            'Fast Startup: off'
            if ($failed) { exit 1 }
            """, 120, Changes: true, NeedsRestart: true),
    ];

    public static LibraryScript? Find(string id) => Items.FirstOrDefault(s => s.Id == id);
}
