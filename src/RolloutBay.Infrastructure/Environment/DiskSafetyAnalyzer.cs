using System.Runtime.InteropServices;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Environment;

/// <summary>
/// Inspects Windows volumes to prevent accidental deployment onto cloud virtual drives
/// (Google Drive, OneDrive, Dokan/WinFsp), non-NTFS filesystems (FAT32/exFAT/ext4),
/// Linux/dual-boot partitions, removable USB sticks, or critically small non-system partitions.
/// </summary>
public sealed class DiskSafetyAnalyzer : IDriveSafetyAnalyzer
{
    private const double MinimumBlockedFreeGb = 2.0;
    private const double CautionLowFreeGb = DriveSafetyAssessment.RecommendedFreeGb;
    private const double CautionSmallNonSystemTotalGb = 80.0;

    private static readonly string[] CloudVolumeKeywords =
    [
        "google drive",
        "googledrive",
        "onedrive",
        "dropbox",
        "icloud",
        "pcloud",
        "mega",
        "nextcloud",
        "owncloud",
        "rclone",
        "raidrive",
        "mountain duck",
        "proton drive",
        "yandex",
        "box drive"
    ];

    private static readonly string[] VirtualDevicePrefixes =
    [
        @"\Device\Volume{",
        @"\Device\Dokan",
        @"\Device\WinFsp",
        @"\Device\GoogleDrive",
        @"\Device\Cloud",
        @"\Device\LanmanRedirector",
        @"\Device\Mup",
        @"\Device\VBoxMiniRdr",
        @"\Device\HGFS",
        @"\??\"
    ];

    private static readonly string[] LinuxHintNames =
    [
        "linux",
        "ubuntu",
        "fedora",
        "debian",
        "arch",
        "kali",
        "manjaro",
        "opensuse",
        "mint",
        "grub",
        "vmlinuz",
        "initrd",
        "wsl",
        "ext4.vhdx"
    ];

    public IReadOnlyList<DriveSafetyAssessment> InspectAllDrives()
    {
        var results = new List<DriveSafetyAssessment>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            results.Add(InspectDriveInfo(drive));
        }

        // Order safely: System NTFS first, then Secondary Allowed, then Caution, then Blocked.
        return results
            .OrderBy(r => (int)r.SafetyLevel)
            .ThenBy(r => r.DriveRoot, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public DriveSafetyAssessment InspectDrive(string driveRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(driveRoot);
        var normalizedRoot = Path.GetPathRoot(driveRoot.Trim()) ?? driveRoot.Trim();

        try
        {
            var drive = new DriveInfo(normalizedRoot);
            return InspectDriveInfo(drive);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return new DriveSafetyAssessment(
                normalizedRoot,
                string.Empty,
                "Unknown",
                "Unknown",
                string.Empty,
                0,
                0,
                false,
                DriveSafetyLevel.Blocked,
                "Engellendi · Erişilemiyor",
                $"Sürücü okunamadı: {ex.Message}",
                [$"Sürücüye erişilemedi: {ex.Message}"]);
        }
    }

    /// <summary>
    /// Pure deterministic classification engine used both in production and in unit tests.
    /// </summary>
    public static DriveSafetyAssessment EvaluateMetadata(
        string driveRoot,
        DriveType driveType,
        bool isReady,
        string volumeLabel,
        string driveFormat,
        string deviceTarget,
        double freeGb,
        double totalGb,
        bool isSystemDrive,
        IReadOnlyList<string> rootEntryNames)
    {
        var findings = new List<string>();
        var blocked = false;
        var caution = false;

        if (!isReady)
        {
            findings.Add("Sürücü hazır değil veya medya takılı değil.");
            return new DriveSafetyAssessment(
                driveRoot,
                volumeLabel,
                driveFormat,
                driveType.ToString(),
                deviceTarget,
                freeGb,
                totalGb,
                isSystemDrive,
                DriveSafetyLevel.Blocked,
                "Engellendi · Hazır Değil",
                "Sürücü hazır değil; kurulum hedefi olarak kullanılamaz.",
                findings);
        }

        // 1. DriveType check
        if (driveType != DriveType.Fixed)
        {
            blocked = true;
            findings.Add($"Sürücü türü '{driveType}' (sabit yerel disk değil — USB/Ağ/Optik medyaya kurulum engellendi).");
        }

        // 2. Cloud / virtual volume label check
        var matchedCloudLabel = CloudVolumeKeywords.FirstOrDefault(k =>
            volumeLabel.Contains(k, StringComparison.OrdinalIgnoreCase));
        if (matchedCloudLabel is not null)
        {
            blocked = true;
            findings.Add($"Bulut / sanal sürücü tespit edildi ('{volumeLabel}'). Bulut senkronizasyon sürücülerine kurulum veri bozulmasına ve güvenlik açığına yol açar.");
        }

        // 3. NT Kernel DeviceTarget check (real physical volumes use \Device\HarddiskVolumeN)
        if (!string.IsNullOrWhiteSpace(deviceTarget))
        {
            var isVirtualDevice = VirtualDevicePrefixes.Any(prefix =>
                deviceTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            var isPhysicalHarddisk = deviceTarget.StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase);

            if (isVirtualDevice || !isPhysicalHarddisk)
            {
                blocked = true;
                findings.Add($"Fiziksel sabit disk bölümü değil (NT hedefi: '{deviceTarget}'). Sanal, SUBST veya bulut sürücüsü engellendi.");
            }
        }

        // 4. Filesystem format check (NTFS / ReFS required for Windows ACL & MSI/MSIX integrity)
        var isWindowsAclFs = string.Equals(driveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)
            || string.Equals(driveFormat, "ReFS", StringComparison.OrdinalIgnoreCase);
        if (!isWindowsAclFs)
        {
            blocked = true;
            findings.Add($"Dosya sistemi '{driveFormat}' — Windows kurulumları ve NTFS güvenlik izinleri (ACL) için desteklenmez.");
        }

        // 5. Linux / Foreign OS root structure detection
        var normalizedEntries = new HashSet<string>(rootEntryNames, StringComparer.OrdinalIgnoreCase);
        var hasLinuxRootTree = (normalizedEntries.Contains("etc") && normalizedEntries.Contains("usr"))
            || normalizedEntries.Contains("vmlinuz")
            || normalizedEntries.Contains("initrd.img");
        if (hasLinuxRootTree)
        {
            blocked = true;
            findings.Add("Kök dizinde Linux sistem klasör yapısı (etc/usr/vmlinuz) tespit edildi. Başka işletim sistemi bölümüne kurulum engellendi.");
        }

        // 6. Critical free space check
        if (freeGb < MinimumBlockedFreeGb)
        {
            blocked = true;
            findings.Add($"Kritik düşük boş alan ({freeGb:F1} GB). Güvenli kurulum için en az {MinimumBlockedFreeGb:F0} GB boş alan gerekir.");
        }

        if (blocked)
        {
            return new DriveSafetyAssessment(
                driveRoot,
                volumeLabel,
                driveFormat,
                driveType.ToString(),
                deviceTarget,
                freeGb,
                totalGb,
                isSystemDrive,
                DriveSafetyLevel.Blocked,
                matchedCloudLabel is not null ? "ENGELLİ · Bulut Sürücüsü"
                    : !isWindowsAclFs ? $"ENGELLİ · {driveFormat}"
                    : hasLinuxRootTree ? "ENGELLİ · Linux Bölümü"
                    : "ENGELLİ · Uygunsuz Disk",
                findings[0],
                findings);
        }

        // 7. Caution heuristics for non-system volumes (small partition / dual-boot Linux / VM / low space)
        if (!isSystemDrive)
        {
            var matchedLinuxHints = rootEntryNames
                .Where(name =>
                    LinuxHintNames.Any(hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase))
                    || name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".vmdk", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".qcow2", StringComparison.OrdinalIgnoreCase))
                .Take(3)
                .ToList();

            if (matchedLinuxHints.Count > 0)
            {
                caution = true;
                findings.Add($"Sistem dışı bölümde Linux / sanal makine / disk imajı izleri bulundu ({string.Join(", ", matchedLinuxHints)}). Dual-boot veya özel bölüm olabilir.");
            }

            if (totalGb > 0 && totalGb <= CautionSmallNonSystemTotalGb)
            {
                caution = true;
                findings.Add($"Sistem dışı küçük bölüm ({totalGb:F1} GB toplam). Dual-boot Linux paylaşımı, kurtarma veya özel ayrılmış disk olabilir.");
            }

            if (freeGb < CautionLowFreeGb)
            {
                caution = true;
                findings.Add($"Düşük boş alan ({freeGb:F1} GB boş). Büyük ofis yazılımları için en az {CautionLowFreeGb:F0} GB önerilir.");
            }
        }
        else if (freeGb < CautionLowFreeGb)
        {
            caution = true;
            findings.Add($"Sistem diskinde boş alan az ({freeGb:F1} GB boş). Kurulum öncesi yer açılması önerilir.");
        }

        if (caution)
        {
            // An ordinary disk that is nearly full must not be described as a special partition.
            var onlyLowSpace = freeGb < CautionLowFreeGb && findings.Count == 1;
            return new DriveSafetyAssessment(
                driveRoot,
                volumeLabel,
                driveFormat,
                driveType.ToString(),
                deviceTarget,
                freeGb,
                totalGb,
                isSystemDrive,
                DriveSafetyLevel.Caution,
                onlyLowSpace ? "UYARI · Boş Alan Az" : "UYARI · Özel / Riskli Bölüm",
                findings[0],
                findings,
                onlyLowSpace);
        }

        if (isSystemDrive)
        {
            findings.Add("Birincil Windows sistem NTFS bölümü — tüm MSI, MSIX ve kurumsal yazılımlar için önerilen güvenli hedef.");
            return new DriveSafetyAssessment(
                driveRoot,
                volumeLabel,
                driveFormat,
                driveType.ToString(),
                deviceTarget,
                freeGb,
                totalGb,
                true,
                DriveSafetyLevel.SafeRecommended,
                "Önerilen · Sistem NTFS",
                "Güvenli Windows sistem diski (NTFS). Tüm kurulum türleriyle tam uyumludur.",
                findings);
        }

        findings.Add("İkincil yerel fiziksel NTFS veri diski. Not: Standart Windows MSI/MSIX paketlerinin çoğu işletim sistemi kuralı gereği yine sistem diskine (C:\\) kurulur.");
        return new DriveSafetyAssessment(
            driveRoot,
            volumeLabel,
            driveFormat,
            driveType.ToString(),
            deviceTarget,
            freeGb,
            totalGb,
            false,
            DriveSafetyLevel.SecondaryAllowed,
            "Uygun · İkincil NTFS",
            "İkincil yerel NTFS diski. Bazı kurulumlar Windows gereği C:\\ kullanmaya devam edebilir.",
            findings);
    }

    private static DriveSafetyAssessment InspectDriveInfo(DriveInfo drive)
    {
        var systemRoot = Path.GetPathRoot(System.Environment.SystemDirectory) ?? @"C:\";
        var isSystemDrive = string.Equals(drive.Name, systemRoot, StringComparison.OrdinalIgnoreCase);

        if (!drive.IsReady)
        {
            return EvaluateMetadata(
                drive.Name,
                drive.DriveType,
                isReady: false,
                volumeLabel: string.Empty,
                driveFormat: "NotReady",
                deviceTarget: QueryDeviceTarget(drive.Name),
                freeGb: 0,
                totalGb: 0,
                isSystemDrive,
                []);
        }

        var freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
        var totalGb = drive.TotalSize / (1024.0 * 1024.0 * 1024.0);
        var deviceTarget = QueryDeviceTarget(drive.Name);
        var rootEntries = ReadRootEntryNamesSafe(drive.Name);

        return EvaluateMetadata(
            drive.Name,
            drive.DriveType,
            isReady: true,
            volumeLabel: drive.VolumeLabel ?? string.Empty,
            driveFormat: drive.DriveFormat ?? string.Empty,
            deviceTarget: deviceTarget,
            freeGb: freeGb,
            totalGb: totalGb,
            isSystemDrive: isSystemDrive,
            rootEntryNames: rootEntries);
    }

    private static string QueryDeviceTarget(string driveRoot)
    {
        if (!OperatingSystem.IsWindows())
        {
            return string.Empty;
        }

        var dosDevice = driveRoot.TrimEnd('\\');
        if (string.IsNullOrWhiteSpace(dosDevice))
        {
            return string.Empty;
        }

        var buffer = new char[512];
        var length = QueryDosDeviceW(dosDevice, buffer, (uint)buffer.Length);
        if (length == 0)
        {
            return string.Empty;
        }

        var nullIndex = Array.IndexOf(buffer, '\0');
        var count = nullIndex >= 0 ? nullIndex : (int)Math.Min(length, (uint)buffer.Length);
        return new string(buffer, 0, count);
    }

    private static List<string> ReadRootEntryNamesSafe(string driveRoot)
    {
        var names = new List<string>();
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(driveRoot).Take(80))
            {
                var name = Path.GetFileName(entry);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore unreadable root directories safely.
        }

        return names;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint QueryDosDeviceW(string lpDeviceName, [Out] char[] lpTargetPath, uint ucchMax);
}
