using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RolloutBay.Domain.Enums;
using RolloutBay.Domain.Models;
using RolloutBay.Infrastructure.Diagnostics;
using RolloutBay.Infrastructure.Security;
using RolloutBay.Infrastructure.Sources;
using Xunit;

namespace RolloutBay.Infrastructure.Tests;

public sealed class AdminLockRedTeamAndCatalogV16Tests : IDisposable
{
    private readonly string _tempRoot;

    public AdminLockRedTeamAndCatalogV16Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"rb-redteam-v10-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore temp cleanup races.
        }
    }

    private (string Workspace, string AnchorDir) CreateIsolatedWorkspace(string name)
    {
        var ws = Path.Combine(_tempRoot, name, "ws");
        var anchor = Path.Combine(_tempRoot, name, "anchors");
        Directory.CreateDirectory(ws);
        Directory.CreateDirectory(anchor);
        return (ws, anchor);
    }

    private static (AdminVaultPayload Vault, PublicKioskBundlePayload Kiosk) BuildSamplePayloads()
    {
        var publicPkg = new PackageDefinition
        {
            Id = "google-chrome",
            DisplayName = "Google Chrome Enterprise",
            Vendor = "Google LLC",
            Version = "135.0",
            Category = "Tarayıcılar",
            InstallerType = InstallerType.Msi,
            Source = new PackageSource { RelativePath = "chrome.msi", WingetId = "Google.Chrome" }
        };

        var secretAdminPkg = new PackageDefinition
        {
            Id = "hidden-vault-tool",
            DisplayName = "SUPER_SECRET_ADMIN_TOOL_XYZ",
            Vendor = "Internal SecOps",
            Version = "9.9",
            Category = "Gizli",
            InstallerType = InstallerType.ExeCustom,
            Source = new PackageSource
            {
                RelativePath = "secret-admin.exe",
                CustomSourceDirectory = @"\\10.99.88.77\ConfidentialSecOpsShare"
            }
        };

        var visibleProfile = new DepartmentProfile
        {
            Id = "reception",
            Name = "Otel Ön Büro",
            Category = "Turizm",
            Description = "Resepsiyon standart seti",
            WorkflowNotes = "INTERNAL-LICENSE-KEY-7788-DO-NOT-EXPOSE",
            VisibleInLockedMode = true,
            PackageIds = [publicPkg.Id]
        };

        var hiddenProfile = new DepartmentProfile
        {
            Id = "vip-it-secret",
            Name = "GIZLI_YONETIM_KURULU_PROFILI",
            Category = "Yönetim",
            Description = "Gizli IT yönetim profili",
            WorkflowNotes = "CONFIDENTIAL-DOMAIN-ADMIN-NOTES",
            VisibleInLockedMode = false,
            PackageIds = [secretAdminPkg.Id]
        };

        var vault = new AdminVaultPayload
        {
            SoftwareCatalog = new SoftwareCatalog { Packages = [publicPkg, secretAdminPkg] },
            ProfileCatalog = new DepartmentProfileCatalog { Profiles = [visibleProfile, hiddenProfile] },
            ProtectedSettingsJson = """{"requireSha256Verification":true,"requireAuthenticodeSignature":true,"language":"tr-TR"}"""
        };

        var kiosk = new PublicKioskBundlePayload
        {
            VisibleProfiles = new DepartmentProfileCatalog
            {
                Profiles =
                [
                    new DepartmentProfile
                    {
                        Id = visibleProfile.Id,
                        Name = visibleProfile.Name,
                        Category = visibleProfile.Category,
                        Description = visibleProfile.Description,
                        WorkflowNotes = string.Empty,
                        VisibleInLockedMode = true,
                        PackageIds = [publicPkg.Id]
                    }
                ]
            },
            ApprovedPackages = new SoftwareCatalog { Packages = [publicPkg] },
            RuntimeSettingsJson = vault.ProtectedSettingsJson
        };

        return (vault, kiosk);
    }

    // ==================== 1. DEFAULT-OFF & PASSPHRASE POLICY ====================

    [Fact]
    public void FreshWorkspace_IsDisabledByDefault()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("default-off");
        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000);

        var status = svc.GetStatus();
        Assert.Equal(AdminLockState.Disabled, status.State);
        Assert.False(status.IsEnabled);
        Assert.False(status.IsUnlocked);
        Assert.False(status.IsTamperDetected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short7")]
    [InlineData("12345678")]
    [InlineData("password123")]
    [InlineData("admin123")]
    [InlineData("aaaaaaaaaaaa")]
    [InlineData("abcdefgh")]
    public void EvaluatePassphraseStrength_RejectsWeakAndCommonPassphrases(string weak)
    {
        var result = AdminLockService.EvaluatePassphraseStrength(weak);
        Assert.False(result.IsAcceptable);
        Assert.True(result.Score <= 1);
    }

    [Theory]
    [InlineData("Tr!Ornek2026#Abcd", 4)]
    [InlineData("Rollout#2026", 3)]
    [InlineData("Ofis2026", 2)]
    public void EvaluatePassphraseStrength_AcceptsStrongPassphrases(string strong, int expectedMinScore)
    {
        var result = AdminLockService.EvaluatePassphraseStrength(strong);
        Assert.True(result.IsAcceptable);
        Assert.True(result.Score >= expectedMinScore);
    }

    // ==================== 2. PRODUCTION 600K PBKDF2 + ZERO PLAINTEXT LEAKAGE ====================

    [Fact]
    public async Task Production600kKdf_EncryptsVault_SignsKiosk_ZeroConfidentialLeakageOnDisk()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("prod-600k");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: AdminLockService.ProductionKdfIterations);
        var enable = await svc.EnableAsync("Entra!Admin#2026$Vault", new AdminLockRules(), vault, kiosk);

        Assert.True(enable.Succeeded);
        Assert.NotNull(enable.RecoveryKey);
        Assert.StartsWith("RBK-", enable.RecoveryKey, StringComparison.Ordinal);

        // Read EVERY file generated on disk and prove ZERO plaintext leakage of confidential data!
        var vaultRaw = await File.ReadAllTextAsync(svc.VaultFilePath);
        var policyRaw = await File.ReadAllTextAsync(svc.PolicyFilePath);
        var kioskRaw = await File.ReadAllTextAsync(svc.KioskBundleFilePath);
        var combinedDisk = vaultRaw + "\n" + policyRaw + "\n" + kioskRaw;

        Assert.DoesNotContain("GIZLI_YONETIM_KURULU_PROFILI", combinedDisk, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SUPER_SECRET_ADMIN_TOOL_XYZ", combinedDisk, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ConfidentialSecOpsShare", combinedDisk, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INTERNAL-LICENSE-KEY-7788-DO-NOT-EXPOSE", combinedDisk, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Entra!Admin#2026$Vault", combinedDisk, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(enable.RecoveryKey!, combinedDisk, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("600000", policyRaw, StringComparison.Ordinal);

        // Lock & verify public kiosk works WITHOUT passphrase
        svc.Lock();
        Assert.False(svc.IsUnlocked);
        Assert.Equal(AdminLockState.Locked, svc.GetStatus().State);

        var (kioskOk, verifiedKiosk, kioskErr) = await svc.LoadVerifiedKioskBundleAsync();
        Assert.True(kioskOk, kioskErr);
        Assert.NotNull(verifiedKiosk);
        Assert.Single(verifiedKiosk!.VisibleProfiles.Profiles);
        Assert.Equal("Otel Ön Büro", verifiedKiosk.VisibleProfiles.Profiles[0].Name);
        Assert.Single(verifiedKiosk.ApprovedPackages.Packages);

        // Unlock with passphrase restores FULL confidential vault
        var unlock = await svc.UnlockWithPassphraseAsync("Entra!Admin#2026$Vault");
        Assert.True(unlock.Succeeded);
        Assert.NotNull(unlock.Vault);
        Assert.Equal(2, unlock.Vault!.ProfileCatalog.Profiles.Count);
        Assert.Equal(2, unlock.Vault.SoftwareCatalog.Packages.Count);
    }

    // ==================== 3. RED-TEAM ATTACK SIMULATIONS ====================

    [Fact]
    public async Task RedTeam_TamperingSignedKioskBundle_FailsClosedOnEcdsaVerification()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-kiosk-tamper");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000);
        var en = await svc.EnableAsync("Strong!Pass2026", new AdminLockRules(), vault, kiosk);
        Assert.True(en.Succeeded);
        svc.Lock();

        // Attacker decodes PayloadBase64, disables Authenticode verification & injects evil profile name, re-encodes!
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(svc.KioskBundleFilePath))!.AsObject();
        var origPayload = Encoding.UTF8.GetString(Convert.FromBase64String(doc["payloadBase64"]!.GetValue<string>()));
        var tamperedPayload = origPayload
            .Replace("\\\"requireAuthenticodeSignature\\\":true", "\\\"requireAuthenticodeSignature\\\":false", StringComparison.Ordinal)
            .Replace("Otel Ön Büro", "HACKED_BY_ATTACKER", StringComparison.Ordinal);
        Assert.NotEqual(origPayload, tamperedPayload);
        doc["payloadBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(tamperedPayload));
        await File.WriteAllTextAsync(svc.KioskBundleFilePath, doc.ToJsonString());

        var (ok, bundle, error) = await svc.LoadVerifiedKioskBundleAsync();
        Assert.False(ok);
        Assert.Null(bundle);
        Assert.Contains("ECDSA", error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RedTeam_CrossBlobCiphertextSubstitution_BlockedByAeadAadDomainSeparation()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-aad-swap");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000);
        var enabled = await svc.EnableAsync("Strong!Pass2026", new AdminLockRules(), vault, kiosk);
        Assert.True(enabled.Succeeded);
        svc.Lock();

        // Attacker substitutes encryptedMasterKeyByRecovery into encryptedMasterKeyByPassphrase!
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(svc.PolicyFilePath))!.AsObject();
        doc["encryptedMasterKeyByPassphrase"] = doc["encryptedMasterKeyByRecovery"]!.DeepClone();
        await File.WriteAllTextAsync(svc.PolicyFilePath, doc.ToJsonString());

        // Even if the attacker passes the Recovery Key into the Passphrase box, HKDF info + AAD purpose mismatch rejects it!
        var attempt = await svc.UnlockWithPassphraseAsync(enabled.RecoveryKey!);
        Assert.False(attempt.Succeeded);
        Assert.False(svc.IsUnlocked);
    }

    [Fact]
    public async Task RedTeam_FlippingSingleBitInVaultCiphertextOrTag_FailsAesGcmAuthentication()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-aes-bitflip");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000);
        await svc.EnableAsync("Strong!Pass2026", new AdminLockRules(), vault, kiosk);
        svc.Lock();

        // Flip 1 bit in AES-256-GCM ciphertext
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(svc.VaultFilePath))!.AsObject();
        var cipherNode = doc["ciphertext"]!.AsObject();
        var rawCipher = Convert.FromBase64String(cipherNode["ciphertextBase64"]!.GetValue<string>());
        rawCipher[rawCipher.Length / 2] ^= 0x01;
        cipherNode["ciphertextBase64"] = Convert.ToBase64String(rawCipher);
        await File.WriteAllTextAsync(svc.VaultFilePath, doc.ToJsonString());

        var unlock = await svc.UnlockWithPassphraseAsync("Strong!Pass2026");
        Assert.False(unlock.Succeeded);
        Assert.Null(unlock.Vault);
        Assert.False(svc.IsUnlocked);
    }

    [Fact]
    public async Task RedTeam_DeletingPolicyFileToBypassLock_TriggersFailClosedTamperAlert()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-rollback-delete");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000);
        await svc.EnableAsync("Strong!Pass2026", new AdminLockRules(), vault, kiosk);
        svc.Lock();

        // Attacker deletes security.policy.json hoping the app starts open!
        File.Delete(svc.PolicyFilePath);

        var status = svc.GetStatus();
        Assert.Equal(AdminLockState.TamperDetected, status.State);
        Assert.True(status.IsTamperDetected);
        Assert.True(status.IsEnabled);

        var (ok, bundle, _) = await svc.LoadVerifiedKioskBundleAsync();
        Assert.False(ok);
        Assert.Null(bundle);
    }

    [Fact]
    public async Task RedTeam_KeySwapAttack_RogueKeypairAndSignedBundleBlockedByDpapiAnchor()
    {
        var (victimWs, victimAnchor) = CreateIsolatedWorkspace("rt-keyswap-victim");
        var (rogueWs, rogueAnchor) = CreateIsolatedWorkspace("rt-keyswap-rogue");
        var (vault, kiosk) = BuildSamplePayloads();

        using var victim = new AdminLockService(victimWs, victimAnchor, kdfIterations: 10_000);
        await victim.EnableAsync("Victim!Pass2026", new AdminLockRules(), vault, kiosk);
        victim.Lock();

        // Attacker creates their own valid policy + signed malicious bundle
        using var rogue = new AdminLockService(rogueWs, rogueAnchor, kdfIterations: 10_000);
        await rogue.EnableAsync("Attacker!Pass99", new AdminLockRules(), vault, kiosk);
        rogue.Lock();

        // Attacker overwrites victim's config files with rogue keypair files!
        File.Copy(rogue.PolicyFilePath, victim.PolicyFilePath, overwrite: true);
        File.Copy(rogue.VaultFilePath, victim.VaultFilePath, overwrite: true);
        File.Copy(rogue.KioskBundleFilePath, victim.KioskBundleFilePath, overwrite: true);

        // Victim's DPAPI anchor pins original PolicyId + PublicKeySha256 -> FAIL CLOSED!
        var status = victim.GetStatus();
        Assert.Equal(AdminLockState.TamperDetected, status.State);
        Assert.True(status.IsTamperDetected);

        var (kioskOk, _, _) = await victim.LoadVerifiedKioskBundleAsync();
        Assert.False(kioskOk);

        var rogueUnlock = await victim.UnlockWithPassphraseAsync("Attacker!Pass99");
        Assert.False(rogueUnlock.Succeeded);
    }

    [Fact]
    public async Task RedTeam_KdfIterationDowngradeAttack_Rejected()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-kdf-downgrade");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 20_000);
        await svc.EnableAsync("Strong!Pass2026", new AdminLockRules(), vault, kiosk);
        svc.Lock();

        // Attacker downgrades kdfIterations in security.policy.json
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(svc.PolicyFilePath))!.AsObject();
        doc["kdfIterations"] = 1000;
        await File.WriteAllTextAsync(svc.PolicyFilePath, doc.ToJsonString());

        Assert.Equal(AdminLockState.TamperDetected, svc.GetStatus().State);
        var unlock = await svc.UnlockWithPassphraseAsync("Strong!Pass2026");
        Assert.False(unlock.Succeeded);
    }

    [Fact]
    public async Task RedTeam_BruteForceLockout_PersistsAcrossAppRestartAndDirectoryClone()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-bruteforce");
        var (vault, kiosk) = BuildSamplePayloads();
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        using (var setup = new AdminLockService(ws, anchor, kdfIterations: 10_000, clock: () => now))
        {
            await setup.EnableAsync("Correct!Pass2026", new AdminLockRules(), vault, kiosk);
            setup.Lock();

            // 5 failed attempts trigger 30s lockout
            for (var i = 1; i <= 5; i++)
            {
                var attempt = await setup.UnlockWithPassphraseAsync($"WrongPass!{i}");
                Assert.False(attempt.Succeeded);
                if (i == 5)
                {
                    Assert.Equal(30, attempt.RemainingLockoutSeconds);
                }
            }
        }

        // Restart app (new instance) AND clone config folder to a second path!
        var clonedWs = Path.Combine(_tempRoot, "rt-bruteforce-clone", "ws");
        Directory.CreateDirectory(Path.Combine(clonedWs, "config"));
        foreach (var file in Directory.GetFiles(Path.Combine(ws, "config")))
        {
            File.Copy(file, Path.Combine(clonedWs, "config", Path.GetFileName(file)), overwrite: true);
        }

        using var clonedSvc = new AdminLockService(clonedWs, anchor, kdfIterations: 10_000, clock: () => now.AddSeconds(10));
        // Even the CORRECT passphrase MUST be blocked while lockout is active!
        var duringLockout = await clonedSvc.UnlockWithPassphraseAsync("Correct!Pass2026");
        Assert.False(duringLockout.Succeeded);
        Assert.True(duringLockout.RemainingLockoutSeconds > 0);

        // Advance past 30s lockout -> original workspace unlocks cleanly
        now = now.AddSeconds(35);
        using var recovered = new AdminLockService(ws, anchor, kdfIterations: 10_000, clock: () => now);
        var ok = await recovered.UnlockWithPassphraseAsync("Correct!Pass2026");
        Assert.True(ok.Succeeded);
        Assert.Equal(0, recovered.GetStatus().FailedAttempts);
    }

    [Fact]
    public async Task RedTeam_UnauthorizedMutationWhileLocked_ThrowsUnauthorizedAccess()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-locked-write");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000);
        await svc.EnableAsync("Strong!Pass2026", new AdminLockRules(), vault, kiosk);
        svc.Lock();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => svc.SaveProtectedStateAsync(vault, kiosk));
    }

    [Fact]
    public async Task RedTeam_IdleAutoLock_ScrubsSessionAndBlocksWrites()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-idle-lock");
        var (vault, kiosk) = BuildSamplePayloads();
        var now = new DateTimeOffset(2026, 12, 23, 14, 0, 0, TimeSpan.Zero);

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000, clock: () => now);
        await svc.EnableAsync("Strong!Pass2026", new AdminLockRules { AutoLockIdleMinutes = 5 }, vault, kiosk);
        Assert.True(svc.IsUnlocked);

        now = now.AddMinutes(4);
        Assert.False(svc.CheckIdleAutoLock());
        Assert.True(svc.IsUnlocked);

        now = now.AddMinutes(2);
        Assert.True(svc.CheckIdleAutoLock());
        Assert.False(svc.IsUnlocked);
        Assert.Equal(AdminLockState.Locked, svc.GetStatus().State);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => svc.SaveProtectedStateAsync(vault, kiosk));
    }

    [Fact]
    public async Task RecoveryKey_RotatesBothPassphraseAndRecoveryKey_AndInvalidatesOldCredentials()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-recovery");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000);
        var enabled = await svc.EnableAsync("Initial!Pass2026", new AdminLockRules(), vault, kiosk);
        Assert.True(enabled.Succeeded);
        var firstRecoveryKey = enabled.RecoveryKey!;
        svc.Lock();

        // Recover & reset passphrase
        var recovered = await svc.RecoverAndResetPassphraseAsync(firstRecoveryKey, "Rotated!NewPass99");
        Assert.True(recovered.Succeeded);
        Assert.NotNull(recovered.NewRecoveryKey);
        Assert.NotEqual(firstRecoveryKey, recovered.NewRecoveryKey);
        Assert.Equal(2, recovered.Vault!.ProfileCatalog.Profiles.Count);
        svc.Lock();

        // Old passphrase & old recovery key MUST BOTH FAIL!
        Assert.False((await svc.UnlockWithPassphraseAsync("Initial!Pass2026")).Succeeded);
        Assert.False((await svc.RecoverAndResetPassphraseAsync(firstRecoveryKey, "Another!Pass99")).Succeeded);

        // New passphrase succeeds!
        Assert.True((await svc.UnlockWithPassphraseAsync("Rotated!NewPass99")).Succeeded);
    }

    [Fact]
    public async Task ChangePassphrase_And_CleanDisable_RestoresVaultAndRemovesLockArtifacts()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-change-disable");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000);
        await svc.EnableAsync("First!Pass2026", new AdminLockRules(), vault, kiosk);

        var (changed, _) = await svc.ChangePassphraseAsync("First!Pass2026", "Second!Pass2026");
        Assert.True(changed);
        svc.Lock();

        Assert.False((await svc.UnlockWithPassphraseAsync("First!Pass2026")).Succeeded);
        Assert.True((await svc.UnlockWithPassphraseAsync("Second!Pass2026")).Succeeded);

        var (disabled, restoredVault, _) = await svc.DisableAsync("Second!Pass2026");
        Assert.True(disabled);
        Assert.NotNull(restoredVault);
        Assert.Equal(2, restoredVault!.ProfileCatalog.Profiles.Count);
        Assert.Equal(AdminLockState.Disabled, svc.GetStatus().State);
        Assert.False(File.Exists(svc.PolicyFilePath));
        Assert.False(File.Exists(svc.VaultFilePath));
        Assert.False(File.Exists(svc.KioskBundleFilePath));
    }

    [Fact]
    public async Task PortableDeployment_CopiedToNewMachineWithoutLocalAnchor_RemainsLockedAndEcdsaVerified()
    {
        var (wsA, anchorA) = CreateIsolatedWorkspace("rt-portable-a");
        var (wsB, anchorB) = CreateIsolatedWorkspace("rt-portable-b");
        var (vault, kiosk) = BuildSamplePayloads();

        using (var pcA = new AdminLockService(wsA, anchorA, kdfIterations: 10_000))
        {
            await pcA.EnableAsync("Portable!Admin26", new AdminLockRules(), vault, kiosk);
            pcA.Lock();
        }

        // Copy config folder to PC B (no local DPAPI anchor yet!)
        Directory.CreateDirectory(Path.Combine(wsB, "config"));
        foreach (var f in Directory.GetFiles(Path.Combine(wsA, "config")))
        {
            File.Copy(f, Path.Combine(wsB, "config", Path.GetFileName(f)), overwrite: true);
        }

        using var pcB = new AdminLockService(wsB, anchorB, kdfIterations: 10_000);
        Assert.Equal(AdminLockState.Locked, pcB.GetStatus().State);

        var (kioskOk, verifiedKiosk, _) = await pcB.LoadVerifiedKioskBundleAsync();
        Assert.True(kioskOk);
        Assert.Single(verifiedKiosk!.VisibleProfiles.Profiles);

        var unlocked = await pcB.UnlockWithPassphraseAsync("Portable!Admin26");
        Assert.True(unlocked.Succeeded);
        Assert.Equal(2, unlocked.Vault!.ProfileCatalog.Profiles.Count);
    }

    [Fact]
    public async Task CrashFuzz_CorruptedAndRandomBytesInSecurityFiles_NeverThrowUnhandled()
    {
        var (ws, anchor) = CreateIsolatedWorkspace("rt-fuzz-crash");
        var (vault, kiosk) = BuildSamplePayloads();

        using var svc = new AdminLockService(ws, anchor, kdfIterations: 10_000);
        await svc.EnableAsync("Fuzz!SafePass26", new AdminLockRules(), vault, kiosk);
        svc.Lock();

        var rng = new Random(42);
        var buf = new byte[256];
        for (var i = 0; i < 30; i++)
        {
            rng.NextBytes(buf);
            var target = (i % 3) switch
            {
                0 => svc.PolicyFilePath,
                1 => svc.KioskBundleFilePath,
                _ => svc.VaultFilePath
            };
            await File.WriteAllBytesAsync(target, buf);

            var status = svc.GetStatus();
            var (kioskOk, _, _) = await svc.LoadVerifiedKioskBundleAsync();
            var unlock = await svc.UnlockWithPassphraseAsync("Fuzz!SafePass26");

            // Must NEVER unlock or trust corrupted state!
            Assert.False(unlock.Succeeded);
            if (target != svc.VaultFilePath)
            {
                Assert.False(kioskOk);
            }
            Assert.True(status.State is AdminLockState.Locked or AdminLockState.TamperDetected);
        }
    }

    [Fact]
    public void SecretRedactor_MasksEmergencyRecoveryKeys()
    {
        var key = AdminLockService.GenerateRecoveryKey();
        var logLine = $"Operator pasted recovery key {key} into support notes.";
        var redacted = SecretRedactor.Redact(logLine);

        Assert.DoesNotContain(key, redacted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED-RECOVERY-KEY]", redacted, StringComparison.Ordinal);
    }

    // ==================== 4. 200-APP ONLINE CATALOG V1.6 INTEGRITY & TOURISM/SMB COVERAGE ====================

    [Fact]
    public void OnlineCatalog_Has355UniqueVerifiedApps_Across15Categories_IncludingTourismAndEnterprise()
    {
        var repoRoot = LocateRepoRoot();
        var catalogFile = Path.Combine(repoRoot, "catalog", "online-office-catalog.json");
        Assert.True(File.Exists(catalogFile), $"Catalog file missing at {catalogFile}");

        var entries = WinGetCatalogSearchService.LoadVerifiedOfficeDatabase(catalogFile);
        Assert.Equal(356, entries.Count);

        var uniqueIds = new HashSet<string>(entries.Select(e => e.WingetId), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(356, uniqueIds.Count);

        var categories = entries.Select(e => e.Category).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal(15, categories.Count);
        Assert.Contains("Turizm, Otelcilik & Çağrı Merkezi", categories);
        Assert.Contains("İşletme, Muhasebe & Proje", categories);

        // Verify zero broken metadata fields across all 200 apps
        foreach (var e in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(e.WingetId));
            Assert.False(string.IsNullOrWhiteSpace(e.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(e.Vendor));
            Assert.False(string.IsNullOrWhiteSpace(e.Category));
            Assert.False(string.IsNullOrWhiteSpace(e.Summary));
            Assert.False(string.IsNullOrWhiteSpace(e.ShortLicense));
            Assert.False(string.IsNullOrWhiteSpace(e.PricingTier));
            Assert.StartsWith("#", e.BrandColorHex, StringComparison.Ordinal);
            Assert.True(e.HomepageUrl is null || Uri.TryCreate(e.HomepageUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps);
        }

        // Verify key International / TR / KKTC Tourism & Enterprise SMB/Mid/Large packages exist
        string[] expectedIds =
        [
            "3CX.Softphone",
            "MicroSIP.MicroSIP",
            "karakun.OpenWebStart",
            "Oracle.JavaRuntimeEnvironment",
            "EclipseAdoptium.Temurin.8.JRE",
            "DeepL.DeepL",
            "Rakuten.Viber",
            "Tencent.WeChat",
            "9NKSQGP7F2NH",
            "Microsoft.SQLServer.2022.Express",
            "LubosHasko.Manager",
            "GnuCash.GnuCash",
            "Canva.Canva",
            "Veeam.VeeamAgent",
            "Cloudflare.Warp",
            "Dell.CommandUpdate",
            "Lenovo.SystemUpdate",
            "Jabra.Direct",
            "Oracle.SQLDeveloper"
        ];

        foreach (var id in expectedIds)
        {
            Assert.True(uniqueIds.Contains(id), $"Expected verified package '{id}' missing from catalog v1.6.");
        }
    }

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "RolloutBay.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate RolloutBay.sln from test output directory.");
    }
}
