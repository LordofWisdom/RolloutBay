using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RolloutBay.Domain.Models;

namespace RolloutBay.Infrastructure.Security;

/// <summary>
/// Enterprise-grade opt-in Admin Lock, RBAC Kiosk Mode, and Cryptographic Configuration Vault.
/// <para>
/// Security Architecture:
/// <list type="bullet">
///   <item>Opt-in (disabled by default); zero overhead until enabled by an IT administrator.</item>
///   <item>PBKDF2-HMAC-SHA256 (600,000 iterations, OWASP 2024+) + 32-byte random salt + HKDF-SHA256 domain separation.</item>
///   <item>AES-256-GCM authenticated encryption (fresh 96-bit nonce, 128-bit tag, strict AAD binding) for the confidential admin vault.</item>
///   <item>ECDSA P-256 (SHA-256) digital signing of the sanitized public kiosk bundle (visible profiles, approved packages, runtime security settings).</item>
///   <item>128-bit Crockford Base32 Emergency Recovery Key wrapping the master vault key (zero hardcoded backdoors).</item>
///   <item>Windows DPAPI-protected local anti-rollback anchor + persistent exponential brute-force throttle.</item>
///   <item>Immediate <see cref="CryptographicOperations.ZeroMemory"/> scrubbing on lock, error, or dispose.</item>
/// </list>
/// </para>
/// </summary>
public sealed class AdminLockService : IDisposable
{
    public const int ProductionKdfIterations = 600_000;
    private const int MaxKdfIterations = 10_000_000; // A few seconds; an edited policy must not block the sign-in for hours.
    public const int MinPassphraseLength = 8;
    public const int MaxPassphraseLength = 256;
    private const int KeySizeBytes = 32;
    private const int SaltSizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const long MaxSecurityFileBytes = 8 * 1024 * 1024; // 8 MB DoS cap
    private const string SchemaVersionV1 = "1.0";
    private const string PolicySignatureName = "signatureBase64";
    private const string CrockfordAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private static readonly byte[] DpapiAnchorEntropy = Encoding.UTF8.GetBytes("RolloutBay.SecurityAnchor.DPAPI.v1");
    private static readonly byte[] DpapiThrottleEntropy = Encoding.UTF8.GetBytes("RolloutBay.BruteForceThrottle.DPAPI.v1");

    private static readonly HashSet<string> WeakPassphrases = new(StringComparer.OrdinalIgnoreCase)
    {
        "12345678", "123456789", "1234567890", "password", "password1", "password123",
        "admin123", "admin1234", "administrator", "qwerty12", "qwerty123", "rolloutbay",
        "letmein1", "welcome1", "00000000", "11111111", "aaaaaaaa", "sifre123", "parola123"
    };

    private static readonly JsonSerializerOptions JsonReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        MaxDepth = 32,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _workspaceRoot;
    private readonly string _configDirectory;
    private readonly string _policyFilePath;
    private readonly string _vaultFilePath;
    private readonly string _kioskBundleFilePath;
    private readonly string _anchorFilePath;
    private readonly string _anchorDirectory;
    private readonly string _throttleFilePath;
    private readonly string _workspaceHashHex;
    private readonly int _kdfIterations;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _sync = new();

    private byte[]? _activeMasterKey;
    private byte[]? _activeSigningPrivateKeyPkcs8;
    private string? _activePolicyId;
    private AdminLockRules _activeRules = new();
    private long _revision;
    private DateTimeOffset _lastAdminActivityUtc;
    private bool _disposed;

    public AdminLockService(string workspaceRoot)
        : this(workspaceRoot, anchorDirectory: null, kdfIterations: ProductionKdfIterations, clock: null)
    {
    }

    /// <summary>
    /// Internal/testable constructor permitting isolated anchor storage, deterministic clocks,
    /// and tuned KDF iterations for high-speed unit/fuzz tests while keeping production locked at 600,000.
    /// </summary>
    public AdminLockService(
        string workspaceRoot,
        string? anchorDirectory,
        int kdfIterations = ProductionKdfIterations,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        if (kdfIterations < 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(kdfIterations), "KDF iterations must be at least 10,000.");
        }

        _workspaceRoot = Path.GetFullPath(workspaceRoot);
        _configDirectory = Path.Combine(_workspaceRoot, "config");
        _policyFilePath = Path.Combine(_configDirectory, "security.policy.json");
        _vaultFilePath = Path.Combine(_configDirectory, "rolloutbay.vault.enc");
        _kioskBundleFilePath = Path.Combine(_configDirectory, "rolloutbay.kiosk.signed.json");
        _kdfIterations = kdfIterations;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);

        var normalizedWorkspace = _workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
        _workspaceHashHex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedWorkspace)));

        var resolvedAnchorDir = string.IsNullOrWhiteSpace(anchorDirectory)
            ? Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "RolloutBay",
                "anchors")
            : Path.GetFullPath(anchorDirectory);

        _anchorDirectory = resolvedAnchorDir;
        _anchorFilePath = Path.Combine(resolvedAnchorDir, $"{_workspaceHashHex[..24]}.anchor.dpapi");
        _throttleFilePath = Path.Combine(resolvedAnchorDir, $"{_workspaceHashHex[..24]}.throttle.dpapi");
    }

    public string PolicyFilePath => _policyFilePath;
    public string VaultFilePath => _vaultFilePath;
    public string KioskBundleFilePath => _kioskBundleFilePath;
    public string AnchorFilePath => _anchorFilePath;

    public bool IsUnlocked
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && _activeMasterKey is not null && _activeSigningPrivateKeyPkcs8 is not null;
            }
        }
    }

    public static PassphraseStrengthAssessment EvaluatePassphraseStrength(string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            return new PassphraseStrengthAssessment(
                0,
                false,
                "Girilmedi",
                "Empty",
                $"En az {MinPassphraseLength} karakterli güçlü bir yönetici parolası belirleyin.",
                $"Enter a strong admin passphrase of at least {MinPassphraseLength} characters.");
        }

        if (passphrase.Length < MinPassphraseLength)
        {
            return new PassphraseStrengthAssessment(
                1,
                false,
                "Çok Kısa",
                "Too Short",
                $"Parola en az {MinPassphraseLength} karakter olmalıdır.",
                $"Passphrase must be at least {MinPassphraseLength} characters.");
        }

        if (passphrase.Length > MaxPassphraseLength)
        {
            return new PassphraseStrengthAssessment(
                0,
                false,
                "Çok Uzun",
                "Too Long",
                $"Parola en fazla {MaxPassphraseLength} karakter olabilir.",
                $"Passphrase must be at most {MaxPassphraseLength} characters.");
        }

        var trimmed = passphrase.Trim();
        if (WeakPassphrases.Contains(trimmed) || trimmed.Distinct().Count() <= 2)
        {
            return new PassphraseStrengthAssessment(
                1,
                false,
                "Zayıf (Tahmin Edilebilir)",
                "Weak (Predictable)",
                "Yaygın veya tekrar eden parolalar kabul edilmez. Harf, rakam ve sembol karıştırın.",
                "Common or repeated passphrases are rejected. Mix letters, digits, and symbols.");
        }

        var hasUpper = passphrase.Any(char.IsUpper);
        var hasLower = passphrase.Any(char.IsLower);
        var hasDigit = passphrase.Any(char.IsDigit);
        var hasSymbol = passphrase.Any(c => !char.IsLetterOrDigit(c));
        var classCount = (hasUpper ? 1 : 0) + (hasLower ? 1 : 0) + (hasDigit ? 1 : 0) + (hasSymbol ? 1 : 0);

        if (passphrase.Length >= 14 && classCount >= 3)
        {
            return new PassphraseStrengthAssessment(
                4,
                true,
                "Mükemmel (Kurumsal)",
                "Excellent (Enterprise)",
                "PBKDF2-SHA256 (600.000 tur) + AES-256-GCM koruması için ideal güçte.",
                "Ideal strength for PBKDF2-SHA256 (600,000 iterations) + AES-256-GCM protection.");
        }

        if (passphrase.Length >= 10 && classCount >= 3)
        {
            return new PassphraseStrengthAssessment(
                3,
                true,
                "Güçlü",
                "Strong",
                "Güçlü parola. Daha fazla güvenlik için 12+ karakter önerilir.",
                "Strong passphrase. 12+ characters recommended for maximum security.");
        }

        if (classCount >= 2 || passphrase.Length >= 12)
        {
            return new PassphraseStrengthAssessment(
                2,
                true,
                "Orta (Kabul Edilebilir)",
                "Fair (Acceptable)",
                "Kabul edilebilir, ancak büyük/küçük harf, rakam ve sembol eklemeniz önerilir.",
                "Acceptable, though adding mixed case, numbers, and symbols is recommended.");
        }

        return new PassphraseStrengthAssessment(
            1,
            false,
            "Zayıf",
            "Weak",
            "En az iki farklı karakter türü (ör. harf + rakam veya sembol) ya da 12+ karakter kullanın.",
            "Use at least two character classes (e.g., letters + digits/symbols) or 12+ characters.");
    }

    public AdminLockStatusSnapshot GetStatus()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_sync)
        {
            var hasPolicy = File.Exists(_policyFilePath);
            var hasVault = File.Exists(_vaultFilePath);
            var anchor = TryReadAnchorLocked(out var anchorCorrupted);
            var provisionalPolicy = hasPolicy ? TryReadPolicyLocked(out _) : null;
            var throttlePolicyId = provisionalPolicy?.PolicyId ?? anchor?.PolicyId;
            var throttle = ReadThrottleStateLocked(throttlePolicyId);
            var remainingLockout = ComputeRemainingLockoutSeconds(throttle);

            // An interrupted setup leaves files that never protected anything: the plain ones are removed only after it.
            if (!hasPolicy && !anchorCorrupted && (anchor is null ? !hasVault : anchor.SetupPending))
            {
                return new AdminLockStatusSnapshot(
                    AdminLockState.Disabled,
                    IsEnabled: false,
                    IsUnlocked: false,
                    IsTamperDetected: false,
                    PolicyId: null,
                    Rules: new AdminLockRules(),
                    FailedAttempts: 0,
                    RemainingLockoutSeconds: 0,
                    TamperReason: null);
            }

            if (anchorCorrupted)
            {
                return BuildTamperSnapshot("Yerel güvenlik çapası (DPAPI anchor) bozulmuş veya değiştirilmiş.", throttle, remainingLockout);
            }

            if (!hasPolicy)
            {
                return BuildTamperSnapshot(
                    "Yönetici kilidi aktifti ancak 'security.policy.json' silinmiş. Yetkisiz kilidi kaldırma girişimi engellendi.",
                    throttle,
                    remainingLockout);
            }

            if (!hasVault)
            {
                return BuildTamperSnapshot(
                    "Şifreli yönetici kasası ('rolloutbay.vault.enc') eksik veya silinmiş.",
                    throttle,
                    remainingLockout);
            }

            var policy = TryReadPolicyLocked(out var policyError);
            if (policy is null)
            {
                return BuildTamperSnapshot(
                    $"Güvenlik politikası okunamadı veya bozulmuş: {policyError}",
                    throttle,
                    remainingLockout);
            }

            if (!ValidateAnchorMatchesPolicy(anchor, policy, out var anchorMismatch))
            {
                return BuildTamperSnapshot(anchorMismatch!, throttle, remainingLockout);
            }

            var isUnlocked = _activeMasterKey is not null
                && _activeSigningPrivateKeyPkcs8 is not null
                && string.Equals(_activePolicyId, policy.PolicyId, StringComparison.Ordinal);

            if (isUnlocked && HasIdleTimeoutExpiredLocked(_activeRules.AutoLockIdleMinutes))
            {
                LockInternalLocked();
                isUnlocked = false;
            }

            // An administrator who is signed in repairs older files with the next save.
            if (!isUnlocked && HasOlderDataFilesLocked(anchor, policy))
            {
                return BuildTamperSnapshot(OlderFilesMessage, throttle, remainingLockout);
            }

            return new AdminLockStatusSnapshot(
                isUnlocked ? AdminLockState.Unlocked : AdminLockState.Locked,
                IsEnabled: true,
                IsUnlocked: isUnlocked,
                IsTamperDetected: false,
                PolicyId: policy.PolicyId,
                Rules: isUnlocked ? _activeRules : ReadTrustedRulesLocked(policy),
                FailedAttempts: throttle.FailedAttempts,
                RemainingLockoutSeconds: remainingLockout,
                TamperReason: null);
        }
    }

    public void RecordAdminActivity()
    {
        lock (_sync)
        {
            if (_activeMasterKey is not null)
            {
                _lastAdminActivityUtc = _clock();
            }
        }
    }

    public bool CheckIdleAutoLock()
    {
        lock (_sync)
        {
            if (_activeMasterKey is null) return false;
            if (HasIdleTimeoutExpiredLocked(_activeRules.AutoLockIdleMinutes))
            {
                LockInternalLocked();
                return true;
            }

            return false;
        }
    }

    public Task<AdminLockEnableResult> EnableAsync(
        string passphrase,
        AdminLockRules rules,
        AdminVaultPayload initialVault,
        PublicKioskBundlePayload initialKiosk,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(initialVault);
        ArgumentNullException.ThrowIfNull(initialKiosk);

        var strength = EvaluatePassphraseStrength(passphrase);
        if (!strength.IsAcceptable)
        {
            return Task.FromResult(new AdminLockEnableResult(false, null, strength.FeedbackTr));
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_sync)
            {
                var status = GetStatus();
                if (status.IsEnabled || status.IsTamperDetected)
                {
                    return new AdminLockEnableResult(false, null, "Yönetici kilidi zaten etkinleştirilmiş veya bütünlük doğrulaması bekliyor.");
                }

                var normalizedRules = NormalizeRules(rules);
                var policyId = Guid.NewGuid().ToString("N");

                var masterKey = new byte[KeySizeBytes];
                var passphraseSalt = new byte[SaltSizeBytes];
                var recoverySalt = new byte[SaltSizeBytes];
                byte[]? passphraseKek = null;
                byte[]? recoveryKek = null;
                byte[]? privateKeyPkcs8 = null;
                byte[]? publicKeySpki = null;

                try
                {
                    RandomNumberGenerator.Fill(masterKey);
                    RandomNumberGenerator.Fill(passphraseSalt);
                    RandomNumberGenerator.Fill(recoverySalt);

                    var recoveryKey = GenerateRecoveryKey();

                    using (var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256))
                    {
                        privateKeyPkcs8 = ecdsa.ExportPkcs8PrivateKey();
                        publicKeySpki = ecdsa.ExportSubjectPublicKeyInfo();
                    }

                    var publicKeySha256 = Convert.ToHexStringLower(SHA256.HashData(publicKeySpki));
                    passphraseKek = DeriveKek(passphrase, passphraseSalt, _kdfIterations, "rolloutbay-passphrase-kek-v1");
                    recoveryKek = DeriveKek(NormalizeRecoveryKey(recoveryKey), recoverySalt, _kdfIterations, "rolloutbay-recovery-kek-v1");

                    var encryptedMasterByPassphrase = EncryptAesGcm(
                        passphraseKek,
                        masterKey,
                        BuildAad(policyId, publicKeySha256, $"master-key-passphrase|iter={_kdfIterations}"));

                    var encryptedMasterByRecovery = EncryptAesGcm(
                        recoveryKek,
                        masterKey,
                        BuildAad(policyId, publicKeySha256, $"master-key-recovery|iter={_kdfIterations}"));

                    var signingWrapKey = DeriveSubkey(masterKey, "rolloutbay-privkey-wrap-v1");
                    EncryptedBlobDocument encryptedSigningKey;
                    try
                    {
                        encryptedSigningKey = EncryptAesGcm(
                            signingWrapKey,
                            privateKeyPkcs8,
                            BuildAad(policyId, publicKeySha256, "signing-key-pkcs8"));
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(signingWrapKey);
                    }

                    var policyDoc = new SecurityPolicyDocument
                    {
                        SchemaVersion = SchemaVersionV1,
                        PolicyId = policyId,
                        CreatedUtc = _clock(),
                        UpdatedUtc = _clock(),
                        KdfAlgorithm = "PBKDF2-HMAC-SHA256",
                        KdfIterations = _kdfIterations,
                        PassphraseSaltBase64 = Convert.ToBase64String(passphraseSalt),
                        RecoverySaltBase64 = Convert.ToBase64String(recoverySalt),
                        PublicKeySpkiBase64 = Convert.ToBase64String(publicKeySpki),
                        PublicKeySha256 = publicKeySha256,
                        EncryptedMasterKeyByPassphrase = encryptedMasterByPassphrase,
                        EncryptedMasterKeyByRecovery = encryptedMasterByRecovery,
                        EncryptedSigningPrivateKey = encryptedSigningKey,
                        Rules = normalizedRules
                    };

                    EnsureSecureDirectory(_configDirectory);
                    _revision = 0;

                    // The sealed anchor comes first and tells a crash in the middle apart from a deleted policy.
                    WriteAnchorLocked(new DpapiAnchorPayload
                    {
                        PolicyId = policyId,
                        PublicKeySha256 = publicKeySha256,
                        WorkspaceHash = _workspaceHashHex,
                        EnabledUtc = policyDoc.CreatedUtc,
                        SetupPending = true
                    });

                    // 1. Write encrypted vault
                    var vaultRevision = WriteEncryptedVaultLocked(masterKey, policyId, publicKeySha256, initialVault);

                    // 2. Write ECDSA-signed public kiosk bundle
                    var kioskRevision = WriteSignedKioskBundleLocked(privateKeyPkcs8, policyId, initialKiosk, normalizedRules);

                    // 3. Write signed policy document
                    policyDoc = WritePolicyLocked(policyDoc, privateKeyPkcs8);

                    // 4. Write DPAPI local anti-rollback anchor & reset throttle
                    AdvanceAnchorLocked(null, policyDoc, vaultRevision, kioskRevision);
                    WriteThrottleStateLocked(new ThrottleStatePayload(), policyId);

                    // 5. Keep admin session unlocked right after setup so they can finish configuring
                    SetActiveSessionLocked(masterKey, privateKeyPkcs8, policyId, normalizedRules);

                    return new AdminLockEnableResult(
                        Succeeded: true,
                        RecoveryKey: recoveryKey,
                        Message: "Yönetici kilidi ve AES-256-GCM yapılandırma şifrelemesi etkinleştirildi. Kurtarma anahtarını güvenli bir yere kaydedin.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(masterKey);
                    CryptographicOperations.ZeroMemory(passphraseSalt);
                    CryptographicOperations.ZeroMemory(recoverySalt);
                    if (passphraseKek is not null) CryptographicOperations.ZeroMemory(passphraseKek);
                    if (recoveryKek is not null) CryptographicOperations.ZeroMemory(recoveryKek);
                    if (privateKeyPkcs8 is not null) CryptographicOperations.ZeroMemory(privateKeyPkcs8);
                }
            }
        }, cancellationToken);
    }

    public Task<AdminUnlockResult> UnlockWithPassphraseAsync(
        string passphrase,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_sync)
            {
                var policy = TryReadPolicyLocked(out var policyError);
                var anchor = TryReadAnchorLocked(out var anchorCorrupted);
                var throttleKeyId = policy?.PolicyId ?? anchor?.PolicyId;
                var throttle = ReadThrottleStateLocked(throttleKeyId);
                var remainingLockout = ComputeRemainingLockoutSeconds(throttle);
                if (remainingLockout > 0)
                {
                    return new AdminUnlockResult(
                        false,
                        null,
                        null,
                        remainingLockout,
                        0,
                        $"Çok fazla hatalı deneme. Lütfen {remainingLockout} saniye bekleyip tekrar deneyin.");
                }

                if (policy is null)
                {
                    return new AdminUnlockResult(false, null, null, 0, 0, $"Güvenlik politikası doğrulanamadı: {policyError}");
                }

                string? anchorError = null;
                if (anchorCorrupted || !ValidateAnchorMatchesPolicy(anchor, policy, out anchorError))
                {
                    return new AdminUnlockResult(false, null, null, 0, 0, anchorError ?? "Yerel güvenlik çapası bütünlük hatası.");
                }

                if (string.IsNullOrEmpty(passphrase) || passphrase.Length > MaxPassphraseLength)
                {
                    return RegisterFailedAttemptLocked(throttle, "Geçersiz yönetici parolası.", policy.PolicyId);
                }

                byte[]? kek = null;
                byte[]? masterKey = null;
                byte[]? signingPrivKey = null;
                try
                {
                    var salt = Convert.FromBase64String(policy.PassphraseSaltBase64);
                    kek = DeriveKek(passphrase, salt, policy.KdfIterations, "rolloutbay-passphrase-kek-v1");

                    masterKey = DecryptAesGcm(
                        kek,
                        policy.EncryptedMasterKeyByPassphrase,
                        BuildAad(policy.PolicyId, policy.PublicKeySha256, $"master-key-passphrase|iter={policy.KdfIterations}"));

                    if (masterKey is null || masterKey.Length != KeySizeBytes)
                    {
                        return RegisterFailedAttemptLocked(throttle, "Yönetici parolası hatalı.", policy.PolicyId);
                    }

                    signingPrivKey = UnwrapSigningPrivateKey(masterKey, policy);
                    if (signingPrivKey is null)
                    {
                        return new AdminUnlockResult(false, null, null, 0, 0, "İmza anahtarı bütünlük doğrulaması başarısız.");
                    }

                    var vault = ReadEncryptedVaultLocked(masterKey, policy.PolicyId, policy.PublicKeySha256);
                    if (vault is null)
                    {
                        return new AdminUnlockResult(false, null, null, 0, 0, "Şifreli kasa (vault) bozulmuş veya değiştirilmiş.");
                    }

                    if (vault.Revision < (anchor?.VaultRevision ?? 0))
                    {
                        return new AdminUnlockResult(false, null, null, 0, 0, OlderFilesMessage);
                    }

                    var kiosk = ReadVerifiedKioskLocked(policy, out _);
                    var rules = ReadTrustedRulesLocked(policy);
                    _revision = NewestRevision(anchor, policy, vault, kiosk);
                    WriteThrottleStateLocked(new ThrottleStatePayload(), policy.PolicyId);
                    UpgradeAndAnchorLocked(anchor, policy, vault, kiosk, rules, masterKey, signingPrivKey);
                    SetActiveSessionLocked(masterKey, signingPrivKey, policy.PolicyId, rules);

                    return new AdminUnlockResult(
                        Succeeded: true,
                        Vault: vault,
                        NewRecoveryKey: null,
                        RemainingLockoutSeconds: 0,
                        RemainingAttemptsBeforeLockout: 5,
                        Message: "Yönetici oturumu açıldı.");
                }
                catch (FormatException)
                {
                    return new AdminUnlockResult(false, null, null, 0, 0, "Güvenlik politikası dosya formatı bozuk.");
                }
                finally
                {
                    if (kek is not null) CryptographicOperations.ZeroMemory(kek);
                    if (masterKey is not null) CryptographicOperations.ZeroMemory(masterKey);
                    if (signingPrivKey is not null) CryptographicOperations.ZeroMemory(signingPrivKey);
                }
            }
        }, cancellationToken);
    }

    public Task<AdminUnlockResult> RecoverAndResetPassphraseAsync(
        string recoveryKey,
        string newPassphrase,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var strength = EvaluatePassphraseStrength(newPassphrase);
        if (!strength.IsAcceptable)
        {
            return Task.FromResult(new AdminUnlockResult(false, null, null, 0, 0, strength.FeedbackTr));
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_sync)
            {
                var policy = TryReadPolicyLocked(out var policyError);
                var anchor = TryReadAnchorLocked(out var anchorCorrupted);
                var throttleKeyId = policy?.PolicyId ?? anchor?.PolicyId;
                var throttle = ReadThrottleStateLocked(throttleKeyId);
                var remainingLockout = ComputeRemainingLockoutSeconds(throttle);
                if (remainingLockout > 0)
                {
                    return new AdminUnlockResult(
                        false,
                        null,
                        null,
                        remainingLockout,
                        0,
                        $"Çok fazla hatalı deneme. Lütfen {remainingLockout} saniye bekleyin.");
                }

                if (policy is null)
                {
                    return new AdminUnlockResult(false, null, null, 0, 0, $"Güvenlik politikası okunamadı: {policyError}");
                }

                string? anchorError = null;
                if (anchorCorrupted || !ValidateAnchorMatchesPolicy(anchor, policy, out anchorError))
                {
                    return new AdminUnlockResult(false, null, null, 0, 0, anchorError ?? "Yerel güvenlik çapası bütünlük hatası.");
                }

                byte[]? recoveryKek = null;
                byte[]? masterKey = null;
                byte[]? signingPrivKey = null;
                byte[]? newPassKek = null;
                byte[]? newRecKek = null;
                var newPassSalt = new byte[SaltSizeBytes];
                var newRecSalt = new byte[SaltSizeBytes];

                try
                {
                    var normalizedRec = NormalizeRecoveryKey(recoveryKey);
                    if (normalizedRec.Length < 16)
                    {
                        return RegisterFailedAttemptLocked(throttle, "Kurtarma anahtarı formatı geçersiz.", policy.PolicyId);
                    }

                    var recSalt = Convert.FromBase64String(policy.RecoverySaltBase64);
                    recoveryKek = DeriveKek(normalizedRec, recSalt, policy.KdfIterations, "rolloutbay-recovery-kek-v1");

                    masterKey = DecryptAesGcm(
                        recoveryKek,
                        policy.EncryptedMasterKeyByRecovery,
                        BuildAad(policy.PolicyId, policy.PublicKeySha256, $"master-key-recovery|iter={policy.KdfIterations}"));

                    if (masterKey is null || masterKey.Length != KeySizeBytes)
                    {
                        return RegisterFailedAttemptLocked(throttle, "Kurtarma anahtarı geçersiz.", policy.PolicyId);
                    }

                    signingPrivKey = UnwrapSigningPrivateKey(masterKey, policy);
                    if (signingPrivKey is null)
                    {
                        return new AdminUnlockResult(false, null, null, 0, 0, "İmza anahtarı doğrulanamadı.");
                    }

                    var vault = ReadEncryptedVaultLocked(masterKey, policy.PolicyId, policy.PublicKeySha256);
                    if (vault is null)
                    {
                        return new AdminUnlockResult(false, null, null, 0, 0, "Şifreli kasa (vault) bozulmuş.");
                    }

                    if (vault.Revision < (anchor?.VaultRevision ?? 0))
                    {
                        return new AdminUnlockResult(false, null, null, 0, 0, OlderFilesMessage);
                    }

                    var kiosk = ReadVerifiedKioskLocked(policy, out _);
                    var rules = ReadTrustedRulesLocked(policy);
                    _revision = NewestRevision(anchor, policy, vault, kiosk);

                    // Rotate passphrase wrap AND issue a fresh one-time recovery key
                    RandomNumberGenerator.Fill(newPassSalt);
                    RandomNumberGenerator.Fill(newRecSalt);
                    var nextRecoveryKey = GenerateRecoveryKey();

                    newPassKek = DeriveKek(newPassphrase, newPassSalt, _kdfIterations, "rolloutbay-passphrase-kek-v1");
                    newRecKek = DeriveKek(NormalizeRecoveryKey(nextRecoveryKey), newRecSalt, _kdfIterations, "rolloutbay-recovery-kek-v1");

                    var updatedPolicy = policy with
                    {
                        UpdatedUtc = _clock(),
                        Rules = rules,
                        KdfIterations = _kdfIterations,
                        PassphraseSaltBase64 = Convert.ToBase64String(newPassSalt),
                        RecoverySaltBase64 = Convert.ToBase64String(newRecSalt),
                        EncryptedMasterKeyByPassphrase = EncryptAesGcm(
                            newPassKek,
                            masterKey,
                            BuildAad(policy.PolicyId, policy.PublicKeySha256, $"master-key-passphrase|iter={_kdfIterations}")),
                        EncryptedMasterKeyByRecovery = EncryptAesGcm(
                            newRecKek,
                            masterKey,
                            BuildAad(policy.PolicyId, policy.PublicKeySha256, $"master-key-recovery|iter={_kdfIterations}"))
                    };

                    updatedPolicy = WritePolicyLocked(updatedPolicy, signingPrivKey);
                    WriteThrottleStateLocked(new ThrottleStatePayload(), updatedPolicy.PolicyId);
                    UpgradeAndAnchorLocked(anchor, updatedPolicy, vault, kiosk, rules, masterKey, signingPrivKey);
                    SetActiveSessionLocked(masterKey, signingPrivKey, updatedPolicy.PolicyId, rules);

                    return new AdminUnlockResult(
                        Succeeded: true,
                        Vault: vault,
                        NewRecoveryKey: nextRecoveryKey,
                        RemainingLockoutSeconds: 0,
                        RemainingAttemptsBeforeLockout: 5,
                        Message: "Kurtarma anahtarı doğrulandı, yeni yönetici parolası tanımlandı ve yeni kurtarma anahtarı oluşturuldu.");
                }
                catch (FormatException)
                {
                    return new AdminUnlockResult(false, null, null, 0, 0, "Politika dosya biçimi bozuk.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(newPassSalt);
                    CryptographicOperations.ZeroMemory(newRecSalt);
                    if (recoveryKek is not null) CryptographicOperations.ZeroMemory(recoveryKek);
                    if (masterKey is not null) CryptographicOperations.ZeroMemory(masterKey);
                    if (signingPrivKey is not null) CryptographicOperations.ZeroMemory(signingPrivKey);
                    if (newPassKek is not null) CryptographicOperations.ZeroMemory(newPassKek);
                    if (newRecKek is not null) CryptographicOperations.ZeroMemory(newRecKek);
                }
            }
        }, cancellationToken);
    }

    public Task<(bool Succeeded, string Message)> ChangePassphraseAsync(
        string currentPassphrase,
        string newPassphrase,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var strength = EvaluatePassphraseStrength(newPassphrase);
        if (!strength.IsAcceptable)
        {
            return Task.FromResult((false, strength.FeedbackTr));
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_sync)
            {
                if (_activeMasterKey is null || _activeSigningPrivateKeyPkcs8 is null)
                {
                    return (false, "Parola değiştirmek için önce yönetici oturumunu açın.");
                }

                var policy = TryReadPolicyLocked(out var policyError);
                if (policy is null)
                {
                    return (false, $"Güvenlik politikası okunamadı: {policyError}");
                }

                var anchor = TryReadAnchorLocked(out var anchorCorrupted);
                string? anchorError = null;
                if (anchorCorrupted || !ValidateAnchorMatchesPolicy(anchor, policy, out anchorError))
                {
                    return (false, anchorError ?? "Yerel güvenlik çapası bütünlük hatası.");
                }

                RaiseRevisionLocked(anchor, policy);

                var throttle = ReadThrottleStateLocked(policy.PolicyId);
                var remainingLockout = ComputeRemainingLockoutSeconds(throttle);
                if (remainingLockout > 0)
                {
                    return (false, $"Çok fazla hatalı deneme. Lütfen {remainingLockout} saniye bekleyin.");
                }

                byte[]? currentKek = null;
                byte[]? verifiedMaster = null;
                byte[]? newKek = null;
                var newSalt = new byte[SaltSizeBytes];

                try
                {
                    var oldSalt = Convert.FromBase64String(policy.PassphraseSaltBase64);
                    currentKek = DeriveKek(currentPassphrase, oldSalt, policy.KdfIterations, "rolloutbay-passphrase-kek-v1");
                    verifiedMaster = DecryptAesGcm(
                        currentKek,
                        policy.EncryptedMasterKeyByPassphrase,
                        BuildAad(policy.PolicyId, policy.PublicKeySha256, $"master-key-passphrase|iter={policy.KdfIterations}"));

                    if (verifiedMaster is null || !CryptographicOperations.FixedTimeEquals(verifiedMaster, _activeMasterKey))
                    {
                        var fail = RegisterFailedAttemptLocked(throttle, "Mevcut yönetici parolası doğrulanamadı.", policy.PolicyId);
                        return (false, fail.Message);
                    }

                    RandomNumberGenerator.Fill(newSalt);
                    newKek = DeriveKek(newPassphrase, newSalt, _kdfIterations, "rolloutbay-passphrase-kek-v1");

                    var updatedPolicy = policy with
                    {
                        UpdatedUtc = _clock(),
                        Rules = _activeRules,
                        KdfIterations = _kdfIterations,
                        PassphraseSaltBase64 = Convert.ToBase64String(newSalt),
                        EncryptedMasterKeyByPassphrase = EncryptAesGcm(
                            newKek,
                            _activeMasterKey,
                            BuildAad(policy.PolicyId, policy.PublicKeySha256, $"master-key-passphrase|iter={_kdfIterations}"))
                    };

                    updatedPolicy = WritePolicyLocked(updatedPolicy, _activeSigningPrivateKeyPkcs8);
                    AdvanceAnchorLocked(anchor, updatedPolicy, vaultRevision: 0, kioskRevision: 0);
                    WriteThrottleStateLocked(new ThrottleStatePayload(), policy.PolicyId);
                    _lastAdminActivityUtc = _clock();
                    return (true, "Yönetici parolası güvenli şekilde güncellendi.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(newSalt);
                    if (currentKek is not null) CryptographicOperations.ZeroMemory(currentKek);
                    if (verifiedMaster is not null) CryptographicOperations.ZeroMemory(verifiedMaster);
                    if (newKek is not null) CryptographicOperations.ZeroMemory(newKek);
                }
            }
        }, cancellationToken);
    }

    public Task SaveProtectedStateAsync(
        AdminVaultPayload vault,
        PublicKioskBundlePayload kioskBundle,
        AdminLockRules? updatedRules = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(kioskBundle);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_sync)
            {
                if (_activeMasterKey is null || _activeSigningPrivateKeyPkcs8 is null || string.IsNullOrEmpty(_activePolicyId))
                {
                    throw new UnauthorizedAccessException("Yönetici oturumu kilitliyken korumalı yapılandırma değiştirilemez.");
                }

                var policy = TryReadPolicyLocked(out var err)
                    ?? throw new InvalidOperationException($"Güvenlik politikası okunamadı: {err}");

                var anchor = TryReadAnchorLocked(out var anchorCorrupted);
                string? anchorError = null;
                if (anchorCorrupted || !ValidateAnchorMatchesPolicy(anchor, policy, out anchorError))
                {
                    throw new InvalidOperationException(anchorError ?? "Yerel güvenlik çapası bütünlük hatası.");
                }

                RaiseRevisionLocked(anchor, policy);

                // The file may have been edited since the sign-in, so its rules are not read again.
                var rules = NormalizeRules(updatedRules ?? _activeRules);
                if (updatedRules is not null)
                {
                    policy = WritePolicyLocked(policy with { UpdatedUtc = _clock(), Rules = rules }, _activeSigningPrivateKeyPkcs8);
                    _activeRules = rules;
                }

                var vaultRevision = WriteEncryptedVaultLocked(_activeMasterKey, policy.PolicyId, policy.PublicKeySha256, vault);
                var kioskRevision = WriteSignedKioskBundleLocked(_activeSigningPrivateKeyPkcs8, policy.PolicyId, kioskBundle, rules);
                AdvanceAnchorLocked(anchor, policy, vaultRevision, kioskRevision);
                _lastAdminActivityUtc = _clock();
            }
        }, cancellationToken);
    }

    public Task<(bool Succeeded, PublicKioskBundlePayload? Bundle, string? ErrorMessage)> LoadVerifiedKioskBundleAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_sync)
            {
                var status = GetStatus();
                if (status.IsTamperDetected)
                {
                    return (false, (PublicKioskBundlePayload?)null, status.TamperReason);
                }

                if (!status.IsEnabled)
                {
                    return (false, (PublicKioskBundlePayload?)null, "Yönetici kilidi etkin değil.");
                }

                var policy = TryReadPolicyLocked(out var policyError);
                if (policy is null)
                {
                    return (false, (PublicKioskBundlePayload?)null, policyError);
                }

                var bundle = ReadVerifiedKioskLocked(policy, out var error);
                return (bundle is not null, bundle, error);
            }
        }, cancellationToken);
    }

    public Task<(bool Succeeded, AdminVaultPayload? RestoredVault, string Message)> DisableAsync(
        string currentPassphrase,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Task.Run(async () =>
        {
            var unlock = await UnlockWithPassphraseAsync(currentPassphrase, cancellationToken).ConfigureAwait(false);
            if (!unlock.Succeeded || unlock.Vault is null)
            {
                return (false, (AdminVaultPayload?)null, unlock.Message);
            }

            lock (_sync)
            {
                var policyId = _activePolicyId;
                LockInternalLocked();
                SafeDeleteFile(_vaultFilePath);
                SafeDeleteFile(_kioskBundleFilePath);
                SafeDeleteFile(_policyFilePath);
                SafeDeleteFile(_anchorFilePath);
                SafeDeleteFile(_throttleFilePath);
                if (!string.IsNullOrWhiteSpace(policyId))
                {
                    SafeDeleteFile(GetPolicyThrottlePath(policyId));
                }

                return (true, unlock.Vault, "Yönetici kilidi kapatıldı ve yapılandırma standart moda geri döndürüldü.");
            }
        }, cancellationToken);
    }

    public void Lock()
    {
        lock (_sync)
        {
            LockInternalLocked();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            LockInternalLocked();
            _disposed = true;
        }
    }

    // ==================== CRYPTO & INTERNAL HELPERS ====================

    // ==================== REVISIONS: OLDER FILES ARE NOT ACCEPTED ====================

    public const string OlderFilesMessage =
        "Güvenlik dosyaları bu bilgisayarda bilinen son sürümden eski (eski bir kopya geri yüklenmiş olabilir).";

    /// <summary>
    /// Every signed or encrypted file carries a revision, and the anchor remembers the newest one seen on this computer.
    /// Newer files are accepted: another Windows account may have saved them, or a crash came before the anchor was written.
    /// The time is part of the number, so a later change also counts as newer when it was made in another copy of the folder.
    /// </summary>
    private long NextRevisionLocked() => _revision = Math.Max(_revision + 1, _clock().ToUnixTimeMilliseconds());

    private static long NewestRevision(DpapiAnchorPayload? anchor, SecurityPolicyDocument policy, AdminVaultPayload? vault, PublicKioskBundlePayload? kiosk) =>
        new[]
        {
            policy.Revision, vault?.Revision ?? 0, kiosk?.Revision ?? 0,
            anchor?.PolicyRevision ?? 0, anchor?.VaultRevision ?? 0, anchor?.KioskRevision ?? 0
        }.Max();

    /// <summary>Another open session may have saved since this one signed in; with the clock set back, its number would be higher.</summary>
    private void RaiseRevisionLocked(DpapiAnchorPayload? anchor, SecurityPolicyDocument policy) =>
        _revision = Math.Max(_revision, NewestRevision(anchor, policy, vault: null, ReadVerifiedKioskLocked(policy, out _)));

    private bool HasOlderDataFilesLocked(DpapiAnchorPayload? anchor, SecurityPolicyDocument policy)
    {
        if (anchor is null) return false;

        // A damaged kiosk file is reported when it is loaded. The number in the vault file is only a first look:
        // the sign-in compares the encrypted one.
        return ReadVerifiedKioskLocked(policy, out _) is { } kiosk && kiosk.Revision < anchor.KioskRevision
            || ReadVaultEnvelopeLocked() is { } vault && vault.Revision < anchor.VaultRevision;
    }

    /// <summary>The rules in a policy file of an earlier version are not signed; the kiosk file holds the same rules signed.</summary>
    private AdminLockRules ReadTrustedRulesLocked(SecurityPolicyDocument policy) =>
        NormalizeRules(policy.Revision > 0 ? policy.Rules : ReadVerifiedKioskLocked(policy, out _)?.Rules);

    /// <summary>Gives the files of an earlier version a revision and records the newest one.</summary>
    private void UpgradeAndAnchorLocked(
        DpapiAnchorPayload? anchor,
        SecurityPolicyDocument policy,
        AdminVaultPayload vault,
        PublicKioskBundlePayload? kiosk,
        AdminLockRules rules,
        byte[] masterKey,
        byte[] signingKey)
    {
        var vaultRevision = vault.Revision;
        var kioskRevision = kiosk?.Revision ?? 0;
        try
        {
            if (vaultRevision == 0) vaultRevision = WriteEncryptedVaultLocked(masterKey, policy.PolicyId, policy.PublicKeySha256, vault);
            if (kiosk is not null && kioskRevision == 0) kioskRevision = WriteSignedKioskBundleLocked(signingKey, policy.PolicyId, kiosk, rules);
            if (policy.Revision == 0) policy = WritePolicyLocked(policy with { Rules = rules }, signingKey);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder may be write-protected. The administrator still gets in; the next sign-in tries again.
        }

        AdvanceAnchorLocked(anchor, policy, vaultRevision, kioskRevision);
    }

    private void AdvanceAnchorLocked(DpapiAnchorPayload? anchor, SecurityPolicyDocument policy, long vaultRevision, long kioskRevision) =>
        WriteAnchorLocked(new DpapiAnchorPayload
        {
            SchemaVersion = SchemaVersionV1,
            PolicyId = policy.PolicyId,
            PublicKeySha256 = policy.PublicKeySha256,
            WorkspaceHash = _workspaceHashHex,
            EnabledUtc = anchor?.EnabledUtc ?? policy.CreatedUtc,
            PolicyRevision = Math.Max(anchor?.PolicyRevision ?? 0, policy.Revision),
            VaultRevision = Math.Max(anchor?.VaultRevision ?? 0, vaultRevision),
            KioskRevision = Math.Max(anchor?.KioskRevision ?? 0, kioskRevision)
        });

    private SecurityPolicyDocument WritePolicyLocked(SecurityPolicyDocument policy, byte[] signingKey)
    {
        policy = policy with { Revision = NextRevisionLocked() };
        var json = JsonNode.Parse(JsonSerializer.SerializeToUtf8Bytes(policy, JsonWriteOptions))!.AsObject();
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(signingKey, out _);
        json[PolicySignatureName] = Convert.ToBase64String(ecdsa.SignData(BuildSignedPolicyMessage(json), HashAlgorithmName.SHA256));
        WriteBytesAtomically(_policyFilePath, Encoding.UTF8.GetBytes(json.ToJsonString(JsonWriteOptions)));
        return policy;
    }

    /// <summary>
    /// Checks the text of the file, not the properties this version knows: a policy written by a later version stays valid.
    /// The key comes from the same file. The anchor, and for the sign-in the encryption, tie it to the real installation.
    /// </summary>
    private static bool IsPolicySignatureValid(string raw, SecurityPolicyDocument policy)
    {
        try
        {
            var json = JsonNode.Parse(raw)!.AsObject();
            var signature = Convert.FromBase64String(json[PolicySignatureName]?.GetValue<string>() ?? string.Empty);
            json.Remove(PolicySignatureName);
            var publicKey = Convert.FromBase64String(policy.PublicKeySpkiBase64);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
            return ConstantTimeAsciiEquals(Convert.ToHexStringLower(SHA256.HashData(publicKey)), policy.PublicKeySha256)
                && ecdsa.VerifyData(BuildSignedPolicyMessage(json), signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static byte[] BuildSignedPolicyMessage(JsonObject policy) =>
        Encoding.UTF8.GetBytes("rolloutbay-policy-sig-v1|" + policy.ToJsonString(CanonicalJsonOptions));

    private PublicKioskBundlePayload? ReadVerifiedKioskLocked(SecurityPolicyDocument policy, out string? error)
    {
        error = null;
        if (!File.Exists(_kioskBundleFilePath))
        {
            error = "İmzalı son kullanıcı paketi ('rolloutbay.kiosk.signed.json') eksik.";
            return null;
        }

        SignedKioskEnvelope? envelope;
        try
        {
            EnsureFileSafeForRead(_kioskBundleFilePath);
            var raw = File.ReadAllText(_kioskBundleFilePath);
            envelope = JsonSerializer.Deserialize<SignedKioskEnvelope>(raw, JsonReadOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or PathSecurityException or UnauthorizedAccessException)
        {
            error = $"İmzalı kilitli paket okunamadı: {ex.Message}";
            return null;
        }

        if (envelope is null
            || !string.Equals(envelope.PolicyId, policy.PolicyId, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(envelope.PayloadBase64)
            || string.IsNullOrWhiteSpace(envelope.SignatureBase64))
        {
            error = "İmzalı kilitli paket politika kimliğiyle eşleşmiyor.";
            return null;
        }

        try
        {
            var payloadBytes = Convert.FromBase64String(envelope.PayloadBase64);
            var signatureBytes = Convert.FromBase64String(envelope.SignatureBase64);
            var publicKeySpki = Convert.FromBase64String(policy.PublicKeySpkiBase64);

            // Verify pinned public key digest first
            var actualPubSha = Convert.ToHexStringLower(SHA256.HashData(publicKeySpki));
            if (!ConstantTimeAsciiEquals(actualPubSha, policy.PublicKeySha256))
            {
                error = "Açık imza anahtarı özeti (SHA-256) uyuşmuyor — müdahale tespit edildi.";
                return null;
            }

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKeySpki, out _);

            // Domain-separated signed message: PolicyId || "\n" || payloadBytes
            var signedInput = BuildSignedKioskMessage(policy.PolicyId, payloadBytes);
            if (!ecdsa.VerifyData(signedInput, signatureBytes, HashAlgorithmName.SHA256))
            {
                error = "ECDSA P-256 dijital imza doğrulaması başarısız — kilitli mod yapılandırması değiştirilmiş!";
                return null;
            }

            var payload = JsonSerializer.Deserialize<PublicKioskBundlePayload>(payloadBytes, JsonReadOptions);
            if (payload is null || !string.Equals(payload.PolicyId, policy.PolicyId, StringComparison.Ordinal))
            {
                error = "Doğrulanan paket içeriği geçersiz.";
                return null;
            }

            return payload;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException)
        {
            error = $"İmza doğrulama hatası: {ex.Message}";
            return null;
        }
    }

    private void SetActiveSessionLocked(byte[] masterKey, byte[] signingPrivKey, string policyId, AdminLockRules rules)
    {
        LockInternalLocked();
        _activeMasterKey = (byte[])masterKey.Clone();
        _activeSigningPrivateKeyPkcs8 = (byte[])signingPrivKey.Clone();
        _activePolicyId = policyId;
        _activeRules = rules;
        _lastAdminActivityUtc = _clock();
    }

    private void LockInternalLocked()
    {
        if (_activeMasterKey is not null)
        {
            CryptographicOperations.ZeroMemory(_activeMasterKey);
            _activeMasterKey = null;
        }

        if (_activeSigningPrivateKeyPkcs8 is not null)
        {
            CryptographicOperations.ZeroMemory(_activeSigningPrivateKeyPkcs8);
            _activeSigningPrivateKeyPkcs8 = null;
        }

        _activePolicyId = null;
    }

    private bool HasIdleTimeoutExpiredLocked(int autoLockIdleMinutes)
    {
        if (autoLockIdleMinutes <= 0) return false;
        return (_clock() - _lastAdminActivityUtc) >= TimeSpan.FromMinutes(autoLockIdleMinutes);
    }

    private long WriteEncryptedVaultLocked(byte[] masterKey, string policyId, string publicKeySha256, AdminVaultPayload vault)
    {
        var vaultEncKey = DeriveSubkey(masterKey, "rolloutbay-vault-enc-v1");
        var revision = NextRevisionLocked();
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(
            new AdminVaultPayload
            {
                SchemaVersion = vault.SchemaVersion,
                UpdatedUtc = vault.UpdatedUtc,
                SoftwareCatalog = vault.SoftwareCatalog,
                ProfileCatalog = vault.ProfileCatalog,
                ProtectedSettingsJson = vault.ProtectedSettingsJson,
                Revision = revision
            },
            CanonicalJsonOptions);
        try
        {
            var blob = EncryptAesGcm(vaultEncKey, plainBytes, BuildAad(policyId, publicKeySha256, "admin-vault-v1"));
            var envelope = new EncryptedVaultEnvelope
            {
                SchemaVersion = SchemaVersionV1,
                PolicyId = policyId,
                UpdatedUtc = _clock(),
                Revision = revision,
                Ciphertext = blob
            };
            WriteJsonAtomically(_vaultFilePath, envelope);
            return revision;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vaultEncKey);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private AdminVaultPayload? ReadEncryptedVaultLocked(byte[] masterKey, string policyId, string publicKeySha256)
    {
        if (ReadVaultEnvelopeLocked() is not { } envelope || !string.Equals(envelope.PolicyId, policyId, StringComparison.Ordinal))
        {
            return null;
        }

        var vaultEncKey = DeriveSubkey(masterKey, "rolloutbay-vault-enc-v1");
        byte[]? plainBytes = null;
        try
        {
            plainBytes = DecryptAesGcm(vaultEncKey, envelope.Ciphertext, BuildAad(policyId, publicKeySha256, "admin-vault-v1"));
            if (plainBytes is null) return null;

            return JsonSerializer.Deserialize<AdminVaultPayload>(plainBytes, JsonReadOptions);
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vaultEncKey);
            if (plainBytes is not null) CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private EncryptedVaultEnvelope? ReadVaultEnvelopeLocked()
    {
        try
        {
            if (!File.Exists(_vaultFilePath)) return null;
            EnsureFileSafeForRead(_vaultFilePath);
            return JsonSerializer.Deserialize<EncryptedVaultEnvelope>(File.ReadAllText(_vaultFilePath), JsonReadOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private long WriteSignedKioskBundleLocked(byte[] privateKeyPkcs8, string policyId, PublicKioskBundlePayload kiosk, AdminLockRules rules)
    {
        var revision = NextRevisionLocked();
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(StampKioskBundle(kiosk, policyId, rules, revision), CanonicalJsonOptions);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(privateKeyPkcs8, out _);

        var signedInput = BuildSignedKioskMessage(policyId, payloadBytes);
        var signature = ecdsa.SignData(signedInput, HashAlgorithmName.SHA256);

        var envelope = new SignedKioskEnvelope
        {
            SchemaVersion = SchemaVersionV1,
            PolicyId = policyId,
            SignedUtc = _clock(),
            PayloadBase64 = Convert.ToBase64String(payloadBytes),
            SignatureBase64 = Convert.ToBase64String(signature)
        };

        WriteJsonAtomically(_kioskBundleFilePath, envelope);
        return revision;
    }

    private static byte[]? UnwrapSigningPrivateKey(byte[] masterKey, SecurityPolicyDocument policy)
    {
        var wrapKey = DeriveSubkey(masterKey, "rolloutbay-privkey-wrap-v1");
        try
        {
            return DecryptAesGcm(
                wrapKey,
                policy.EncryptedSigningPrivateKey,
                BuildAad(policy.PolicyId, policy.PublicKeySha256, "signing-key-pkcs8"));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }
    }

    private SecurityPolicyDocument? TryReadPolicyLocked(out string? error)
    {
        error = null;
        try
        {
            EnsureFileSafeForRead(_policyFilePath);
            var raw = File.ReadAllText(_policyFilePath);
            var doc = JsonSerializer.Deserialize<SecurityPolicyDocument>(raw, JsonReadOptions);
            if (doc is null
                || string.IsNullOrWhiteSpace(doc.PolicyId)
                || string.IsNullOrWhiteSpace(doc.PublicKeySpkiBase64)
                || string.IsNullOrWhiteSpace(doc.PublicKeySha256)
                || doc.KdfIterations < _kdfIterations
                || doc.KdfIterations > MaxKdfIterations
                || doc.Revision < 0)
            {
                error = "Eksik, geçersiz veya zayıflatılmış politika alanları.";
                return null;
            }

            // Files of an earlier version have neither revision nor signature. The anchor refuses such a file once a signed one was seen.
            if (doc.Revision > 0 && !IsPolicySignatureValid(raw, doc))
            {
                error = "Politika dosyasının dijital imzası geçersiz; dosya değiştirilmiş.";
                return null;
            }

            return doc;
        }
        catch (Exception ex) when (ex is IOException or JsonException or PathSecurityException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    private DpapiAnchorPayload? TryReadAnchorLocked(out bool corrupted)
    {
        corrupted = false;
        if (!File.Exists(_anchorFilePath))
        {
            return null;
        }

        try
        {
            EnsureFileSafeForRead(_anchorFilePath);
            var protectedBytes = File.ReadAllBytes(_anchorFilePath);
            var plainBytes = DpapiHelper.UnprotectCurrentUser(protectedBytes, DpapiAnchorEntropy);
            try
            {
                var anchor = JsonSerializer.Deserialize<DpapiAnchorPayload>(plainBytes, JsonReadOptions);
                if (anchor is null || string.IsNullOrWhiteSpace(anchor.PolicyId) || string.IsNullOrWhiteSpace(anchor.PublicKeySha256))
                {
                    corrupted = true;
                    return null;
                }

                return anchor;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or PathSecurityException)
        {
            corrupted = true;
            return null;
        }
    }

    private void WriteAnchorLocked(DpapiAnchorPayload anchor)
    {
        var dir = Path.GetDirectoryName(_anchorFilePath)!;
        EnsureSecureDirectory(dir);
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(anchor, CanonicalJsonOptions);
        try
        {
            var protectedBytes = DpapiHelper.ProtectCurrentUser(plainBytes, DpapiAnchorEntropy);
            WriteBytesAtomically(_anchorFilePath, protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private string GetPolicyThrottlePath(string policyId)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"policy-throttle:{policyId}")));
        return Path.Combine(_anchorDirectory, $"pid-{hash[..24]}.throttle.dpapi");
    }

    private ThrottleStatePayload ReadThrottleStateLocked(string? policyId = null)
    {
        var candidates = new List<string> { _throttleFilePath };
        if (!string.IsNullOrWhiteSpace(policyId))
        {
            candidates.Add(GetPolicyThrottlePath(policyId));
        }

        ThrottleStatePayload strictest = new();
        foreach (var path in candidates)
        {
            var state = ReadSingleThrottleFileLocked(path);
            if (state.FailedAttempts > strictest.FailedAttempts
                || (state.LockedUntilUtc ?? DateTimeOffset.MinValue) > (strictest.LockedUntilUtc ?? DateTimeOffset.MinValue))
            {
                strictest = state;
            }
        }

        return strictest;
    }

    private ThrottleStatePayload ReadSingleThrottleFileLocked(string path)
    {
        if (!File.Exists(path))
        {
            return new ThrottleStatePayload();
        }

        try
        {
            EnsureFileSafeForRead(path);
            var protectedBytes = File.ReadAllBytes(path);
            var plainBytes = DpapiHelper.UnprotectCurrentUser(protectedBytes, DpapiThrottleEntropy);
            try
            {
                return JsonSerializer.Deserialize<ThrottleStatePayload>(plainBytes, JsonReadOptions)
                    ?? new ThrottleStatePayload();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or PathSecurityException)
        {
            // Fail safe: if throttle file was tampered with, impose a conservative 60s cooldown!
            return new ThrottleStatePayload
            {
                FailedAttempts = 5,
                LockedUntilUtc = _clock().AddSeconds(60)
            };
        }
    }

    private void WriteThrottleStateLocked(ThrottleStatePayload state, string? policyId = null)
    {
        EnsureSecureDirectory(_anchorDirectory);
        var plainBytes = JsonSerializer.SerializeToUtf8Bytes(state, CanonicalJsonOptions);
        try
        {
            var protectedBytes = DpapiHelper.ProtectCurrentUser(plainBytes, DpapiThrottleEntropy);
            WriteBytesAtomically(_throttleFilePath, protectedBytes);
            if (!string.IsNullOrWhiteSpace(policyId))
            {
                WriteBytesAtomically(GetPolicyThrottlePath(policyId), protectedBytes);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    private AdminUnlockResult RegisterFailedAttemptLocked(ThrottleStatePayload current, string baseMessage, string? policyId = null)
    {
        var nextAttempts = current.FailedAttempts + 1;
        var lockoutSeconds = nextAttempts switch
        {
            < 5 => 0,
            5 => 30,
            6 => 60,
            7 => 120,
            8 => 300,
            _ => 900
        };

        var updated = new ThrottleStatePayload
        {
            FailedAttempts = nextAttempts,
            LockedUntilUtc = lockoutSeconds > 0 ? _clock().AddSeconds(lockoutSeconds) : null
        };
        WriteThrottleStateLocked(updated, policyId);

        var remainingBeforeLockout = Math.Max(0, 5 - nextAttempts);
        var message = lockoutSeconds > 0
            ? $"{baseMessage} Güvenlik koruması nedeniyle {lockoutSeconds} saniye geçici kilit uygulandı."
            : $"{baseMessage} Kalan deneme hakkı: {remainingBeforeLockout}.";

        return new AdminUnlockResult(
            Succeeded: false,
            Vault: null,
            NewRecoveryKey: null,
            RemainingLockoutSeconds: lockoutSeconds,
            RemainingAttemptsBeforeLockout: remainingBeforeLockout,
            Message: message);
    }

    private int ComputeRemainingLockoutSeconds(ThrottleStatePayload throttle)
    {
        if (throttle.LockedUntilUtc is null) return 0;
        var diff = throttle.LockedUntilUtc.Value - _clock();
        return diff > TimeSpan.Zero ? (int)Math.Ceiling(diff.TotalSeconds) : 0;
    }

    private bool ValidateAnchorMatchesPolicy(DpapiAnchorPayload? anchor, SecurityPolicyDocument policy, out string? error)
    {
        error = null;
        if (anchor is null)
        {
            // Portable workspace copied to a new PC — policy + vault still enforce locked mode!
            return true;
        }

        if (!string.Equals(anchor.WorkspaceHash, _workspaceHashHex, StringComparison.OrdinalIgnoreCase))
        {
            error = "Yerel güvenlik çapası çalışma alanı kimliğiyle uyuşmuyor.";
            return false;
        }

        if (!ConstantTimeAsciiEquals(anchor.PolicyId, policy.PolicyId)
            || !ConstantTimeAsciiEquals(anchor.PublicKeySha256, policy.PublicKeySha256))
        {
            error = "Güvenlik politikası veya imza anahtarı değiştirilmiş (Key-Swap / Rollback saldırısı engellendi)!";
            return false;
        }

        if (policy.Revision < anchor.PolicyRevision)
        {
            error = OlderFilesMessage;
            return false;
        }

        return true;
    }

    private static AdminLockStatusSnapshot BuildTamperSnapshot(string reason, ThrottleStatePayload throttle, int remainingLockout) =>
        new(
            AdminLockState.TamperDetected,
            IsEnabled: true,
            IsUnlocked: false,
            IsTamperDetected: true,
            PolicyId: null,
            Rules: new AdminLockRules(),
            FailedAttempts: throttle.FailedAttempts,
            RemainingLockoutSeconds: remainingLockout,
            TamperReason: reason);

    private static PublicKioskBundlePayload StampKioskBundle(PublicKioskBundlePayload input, string policyId, AdminLockRules rules, long revision) =>
        new()
        {
            SchemaVersion = SchemaVersionV1,
            PolicyId = policyId,
            IssuedUtc = DateTimeOffset.UtcNow,
            Rules = rules,
            VisibleProfiles = input.VisibleProfiles,
            ApprovedPackages = input.ApprovedPackages,
            RuntimeSettingsJson = input.RuntimeSettingsJson,
            Revision = revision
        };

    private static AdminLockRules NormalizeRules(AdminLockRules? rules)
    {
        var r = rules ?? new AdminLockRules();
        return new AdminLockRules
        {
            LockDepartmentProfiles = r.LockDepartmentProfiles,
            LockSoftwareCatalog = r.LockSoftwareCatalog,
            LockSettings = r.LockSettings,
            LockRawDiagnostics = r.LockRawDiagnostics,
            BlockUninstallWhenLocked = r.BlockUninstallWhenLocked,
            HideWorkflowNotesWhenLocked = r.HideWorkflowNotesWhenLocked,
            LockInstallModeSelector = r.LockInstallModeSelector,
            AutoLockIdleMinutes = Math.Clamp(r.AutoLockIdleMinutes, 0, 120)
        };
    }

    private static byte[] DeriveKek(string secret, byte[] salt, int iterations, string contextInfo)
    {
        var secretBytes = Encoding.UTF8.GetBytes(secret);
        byte[]? pbkdf2Out = null;
        try
        {
            pbkdf2Out = Rfc2898DeriveBytes.Pbkdf2(secretBytes, salt, iterations, HashAlgorithmName.SHA256, KeySizeBytes);
            return DeriveSubkey(pbkdf2Out, contextInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
            if (pbkdf2Out is not null) CryptographicOperations.ZeroMemory(pbkdf2Out);
        }
    }

    private static byte[] DeriveSubkey(byte[] ikm, string infoLabel) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, KeySizeBytes, salt: default, info: Encoding.UTF8.GetBytes(infoLabel));

    private static byte[] BuildAad(string policyId, string publicKeySha256, string purpose) =>
        Encoding.UTF8.GetBytes($"rolloutbay-aead-v1|{policyId}|{publicKeySha256}|{purpose}");

    private static byte[] BuildSignedKioskMessage(string policyId, byte[] payloadBytes)
    {
        var prefix = Encoding.UTF8.GetBytes($"rolloutbay-kiosk-sig-v1|{policyId}|");
        var combined = new byte[prefix.Length + payloadBytes.Length];
        Buffer.BlockCopy(prefix, 0, combined, 0, prefix.Length);
        Buffer.BlockCopy(payloadBytes, 0, combined, prefix.Length, payloadBytes.Length);
        return combined;
    }

    private static EncryptedBlobDocument EncryptAesGcm(byte[] key, byte[] plaintext, byte[] aad)
    {
        var nonce = new byte[NonceSizeBytes];
        RandomNumberGenerator.Fill(nonce);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSizeBytes];

        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);

        return new EncryptedBlobDocument
        {
            NonceBase64 = Convert.ToBase64String(nonce),
            TagBase64 = Convert.ToBase64String(tag),
            CiphertextBase64 = Convert.ToBase64String(ciphertext)
        };
    }

    private static byte[]? DecryptAesGcm(byte[] key, EncryptedBlobDocument blob, byte[] aad)
    {
        if (blob is null
            || string.IsNullOrWhiteSpace(blob.NonceBase64)
            || string.IsNullOrWhiteSpace(blob.TagBase64)
            || blob.CiphertextBase64 is null)
        {
            return null;
        }

        try
        {
            var nonce = Convert.FromBase64String(blob.NonceBase64);
            var tag = Convert.FromBase64String(blob.TagBase64);
            var ciphertext = Convert.FromBase64String(blob.CiphertextBase64);
            if (nonce.Length != NonceSizeBytes || tag.Length != TagSizeBytes)
            {
                return null;
            }

            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return plaintext;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    public static string GenerateRecoveryKey()
    {
        // 128-bit cryptographic entropy encoded as 26 Crockford Base32 chars grouped in 4s: RBK-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XX
        var entropy = new byte[16];
        RandomNumberGenerator.Fill(entropy);
        try
        {
            var sb = new StringBuilder(32);
            var bitBuffer = 0;
            var bitsLeft = 0;
            foreach (var b in entropy)
            {
                bitBuffer = (bitBuffer << 8) | b;
                bitsLeft += 8;
                while (bitsLeft >= 5)
                {
                    bitsLeft -= 5;
                    var idx = (bitBuffer >> bitsLeft) & 0x1F;
                    sb.Append(CrockfordAlphabet[idx]);
                }
            }

            if (bitsLeft > 0)
            {
                var idx = (bitBuffer << (5 - bitsLeft)) & 0x1F;
                sb.Append(CrockfordAlphabet[idx]);
            }

            var raw = sb.ToString();
            var formatted = new StringBuilder("RBK");
            for (var i = 0; i < raw.Length; i += 4)
            {
                formatted.Append('-');
                formatted.Append(raw.AsSpan(i, Math.Min(4, raw.Length - i)));
            }

            return formatted.ToString();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(entropy);
        }
    }

    private static string NormalizeRecoveryKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var cleaned = new string(raw.Trim().ToUpperInvariant().Where(c => char.IsLetterOrDigit(c)).ToArray());
        if (cleaned.StartsWith("RBK", StringComparison.Ordinal))
        {
            cleaned = cleaned[3..];
        }

        return cleaned;
    }

    private static bool ConstantTimeAsciiEquals(string a, string b)
    {
        var bytesA = Encoding.ASCII.GetBytes(a ?? string.Empty);
        var bytesB = Encoding.ASCII.GetBytes(b ?? string.Empty);
        return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }

    private void EnsureSecureDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        var root = directory.StartsWith(_anchorDirectory, StringComparison.OrdinalIgnoreCase)
            ? _anchorDirectory
            : _workspaceRoot;
        PathGuard.EnsureNoReparsePointInPath(root, directory);
    }

    private void EnsureFileSafeForRead(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        var root = full.StartsWith(_anchorDirectory, StringComparison.OrdinalIgnoreCase)
            ? _anchorDirectory
            : _workspaceRoot;
        PathGuard.EnsureNoReparsePointInPath(root, full);
        var info = new FileInfo(full);
        if (info.Length > MaxSecurityFileBytes)
        {
            throw new PathSecurityException($"Güvenlik dosyası azami boyutu (8 MB) aşıyor: '{Path.GetFileName(full)}'.");
        }
    }

    private void WriteJsonAtomically<T>(string path, T payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonWriteOptions);
        WriteBytesAtomically(path, bytes);
    }

    private void WriteBytesAtomically(string path, byte[] bytes)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            EnsureSecureDirectory(dir);
        }

        if (File.Exists(full))
        {
            var root = full.StartsWith(_anchorDirectory, StringComparison.OrdinalIgnoreCase)
                ? _anchorDirectory
                : _workspaceRoot;
            PathGuard.EnsureNoReparsePointInPath(root, full);
        }

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            SafeDeleteFile(tempPath);
            throw;
        }
    }

    private static void SafeDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                if (!attrs.HasFlag(FileAttributes.ReparsePoint))
                {
                    File.Delete(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore cleanup failure.
        }
    }

    private sealed record EncryptedBlobDocument
    {
        public string NonceBase64 { get; init; } = string.Empty;
        public string TagBase64 { get; init; } = string.Empty;
        public string CiphertextBase64 { get; init; } = string.Empty;
    }

    private sealed record SecurityPolicyDocument
    {
        public string SchemaVersion { get; init; } = SchemaVersionV1;
        public string PolicyId { get; init; } = string.Empty;
        public DateTimeOffset CreatedUtc { get; init; }
        public DateTimeOffset UpdatedUtc { get; init; }
        public string KdfAlgorithm { get; init; } = "PBKDF2-HMAC-SHA256";
        public int KdfIterations { get; init; } = ProductionKdfIterations;
        public string PassphraseSaltBase64 { get; init; } = string.Empty;
        public string RecoverySaltBase64 { get; init; } = string.Empty;
        public string PublicKeySpkiBase64 { get; init; } = string.Empty;
        public string PublicKeySha256 { get; init; } = string.Empty;
        public EncryptedBlobDocument EncryptedMasterKeyByPassphrase { get; init; } = new();
        public EncryptedBlobDocument EncryptedMasterKeyByRecovery { get; init; } = new();
        public EncryptedBlobDocument EncryptedSigningPrivateKey { get; init; } = new();
        public AdminLockRules Rules { get; init; } = new();
        public long Revision { get; init; }
    }

    private sealed record EncryptedVaultEnvelope
    {
        public string SchemaVersion { get; init; } = SchemaVersionV1;
        public string PolicyId { get; init; } = string.Empty;
        public DateTimeOffset UpdatedUtc { get; init; }
        public long Revision { get; init; }
        public EncryptedBlobDocument Ciphertext { get; init; } = new();
    }

    private sealed record SignedKioskEnvelope
    {
        public string SchemaVersion { get; init; } = SchemaVersionV1;
        public string PolicyId { get; init; } = string.Empty;
        public DateTimeOffset SignedUtc { get; init; }
        public string PayloadBase64 { get; init; } = string.Empty;
        public string SignatureBase64 { get; init; } = string.Empty;
    }

    private sealed class DpapiAnchorPayload
    {
        public string SchemaVersion { get; init; } = SchemaVersionV1;
        public string PolicyId { get; init; } = string.Empty;
        public string PublicKeySha256 { get; init; } = string.Empty;
        public string WorkspaceHash { get; init; } = string.Empty;
        public DateTimeOffset EnabledUtc { get; init; }
        public long PolicyRevision { get; init; }
        public long VaultRevision { get; init; }
        public long KioskRevision { get; init; }
        public bool SetupPending { get; init; }
    }

    private sealed class ThrottleStatePayload
    {
        public int FailedAttempts { get; init; }
        public DateTimeOffset? LockedUntilUtc { get; init; }
    }
}
