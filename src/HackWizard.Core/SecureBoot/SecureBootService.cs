#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;

namespace HackWizard.Core.SecureBoot;

public sealed record SecureBootStatus(
    bool IsUefi, bool SecureBootOn, bool SetupMode, bool KeysCreated, bool BackupTaken,
    bool OurPkEnrolled, bool OurKekEnrolled, bool OurDbEnrolled, int MicrosoftCertsInDb, string? Error)
{
    public bool FullyEnrolled => OurPkEnrolled && OurKekEnrolled && OurDbEnrolled;
}

public sealed record SignResult(string File, bool Ok, string Message);

/// <summary>
/// Boot OpenCore with UEFI Secure Boot ON: key generation, Authenticode signing of the EFI folder,
/// firmware key backup and enrollment (via Setup Mode), trusting extra files, and config.plist checks.
/// </summary>
public sealed class SecureBootService
{
    public string Root { get; }
    private string KeysDir => Path.Combine(Root, "keys");
    private string BackupDir => Path.Combine(Root, "firmware-backup");
    private string UnsignedDir => Path.Combine(Root, "unsigned-originals");

    public SecureBootService(string? root = null) =>
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HackWizard", "secureboot");

    // ------------------------------------------------------------------ "keep Secure Boot on" choice (survives restarts)

    private string FlagPath => Path.Combine(Root, "enabled.flag");
    public bool Enabled
    {
        get => File.Exists(FlagPath);
        set
        {
            if (value) { Directory.CreateDirectory(Root); File.WriteAllText(FlagPath, DateTime.Now.ToString("O")); }
            else if (File.Exists(FlagPath)) File.Delete(FlagPath);
        }
    }

    // ------------------------------------------------------------------ keys

    public bool KeysExist => new[] { "PK", "KEK", "db" }.All(n => File.Exists(Path.Combine(KeysDir, n + ".pfx")));
    public bool BackupExists => File.Exists(Path.Combine(BackupDir, "db.bin")) && File.Exists(Path.Combine(BackupDir, "KEK.bin"));

    public Guid OwnerGuid
    {
        get
        {
            var p = Path.Combine(KeysDir, "owner-guid.txt");
            return File.Exists(p) ? Guid.Parse(File.ReadAllText(p).Trim()) : Guid.Empty;
        }
    }

    public X509Certificate2 LoadKey(string name)
    {
        var p = Path.Combine(KeysDir, name + ".pfx");
        if (!File.Exists(p)) throw new InvalidOperationException("Secure Boot keys have not been created yet.");
        return new X509Certificate2(File.ReadAllBytes(p), (string?)null, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
    }

    public void CreateKeys(Action<string> log, bool overwrite = false)
    {
        if (KeysExist && !overwrite) { log("Keys already exist - keeping them."); return; }
        Directory.CreateDirectory(KeysDir);
        LockDownFolder(Root, log);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd");
        foreach (var name in new[] { "PK", "KEK", "db" })
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest($"CN=HackWizard {name} ({Environment.MachineName} {stamp})", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, false));
            if (name == "db") req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.3") }, false));
            req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(30));
            File.WriteAllBytes(Path.Combine(KeysDir, name + ".pfx"), cert.Export(X509ContentType.Pfx));
            File.WriteAllBytes(Path.Combine(KeysDir, name + ".cer"), cert.Export(X509ContentType.Cert));
            log($"Created {name} key: {cert.Subject}");
        }
        File.WriteAllText(Path.Combine(KeysDir, "owner-guid.txt"), Guid.NewGuid().ToString());
        log($"Keys saved in {KeysDir} (Administrators only).");
    }

    private static void LockDownFolder(string dir, Action<string> log)
    {
        Directory.CreateDirectory(dir);
        var r = RunTool("icacls.exe", $"\"{dir}\" /inheritance:r /grant:r *S-1-5-32-544:(OI)(CI)F *S-1-5-18:(OI)(CI)F");
        if (r.ExitCode != 0) log("Warning: could not restrict folder permissions: " + r.Output.Trim());
    }

    // ------------------------------------------------------------------ status

    public SecureBootStatus GetStatus()
    {
        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !UefiFirmware.IsUefi)
                return new(false, false, false, KeysExist, BackupExists, false, false, false, 0, "This PC is not booted in UEFI mode.");
            bool sb = UefiFirmware.ReadByte("SecureBoot") == 1;
            bool setup = UefiFirmware.ReadByte("SetupMode") == 1;
            var pk = UefiFirmware.Read("PK");
            var kek = UefiFirmware.Read("KEK");
            var db = UefiFirmware.Read("db");
            bool ourPk = false, ourKek = false, ourDb = false;
            if (KeysExist)
            {
                ourPk = Esl.ContainsCert(pk, File.ReadAllBytes(Path.Combine(KeysDir, "PK.cer")));
                ourKek = Esl.ContainsCert(kek, File.ReadAllBytes(Path.Combine(KeysDir, "KEK.cer")));
                ourDb = Esl.ContainsCert(db, File.ReadAllBytes(Path.Combine(KeysDir, "db.cer")));
            }
            return new(true, sb, setup, KeysExist, BackupExists, ourPk, ourKek, ourDb, CountMicrosoft(db), null);
        }
        catch (Exception ex)
        {
            return new(true, false, false, KeysExist, BackupExists, false, false, false, 0, ex.Message);
        }
    }

    private static int CountMicrosoft(byte[]? eslBlob) =>
        Esl.Parse(eslBlob).Count(e => e.IsX509 && e.Describe().Contains("Microsoft", StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ backup

    public void BackupFirmwareKeys(Action<string> log)
    {
        Directory.CreateDirectory(BackupDir);
        if (UefiFirmware.ReadByte("SetupMode") == 1)
        {
            log("The laptop is already in Setup Mode, so its keys are empty - the firmware's factory defaults will be used instead.");
            return;
        }
        foreach (var name in new[] { "PK", "KEK", "db", "dbx" })
        {
            var data = UefiFirmware.Read(name);
            if (data == null) { log($"  {name}: (empty)"); continue; }
            File.WriteAllBytes(Path.Combine(BackupDir, name + ".bin"), data);
            log($"  {name}: backed up ({Esl.Parse(data).Count} entries)");
        }
        log($"BIOS keys backed up to {BackupDir}. Microsoft certificates in db: {CountMicrosoft(UefiFirmware.Read("db"))}.");
    }

    private byte[]? ExistingKeys(string name, Action<string> log)
    {
        var p = Path.Combine(BackupDir, name + ".bin");
        if (File.Exists(p)) { log($"  {name}: using backup taken before Setup Mode"); return File.ReadAllBytes(p); }
        var d = UefiFirmware.Read(name + "Default", UefiFirmware.GlobalVariable);
        if (d != null) log($"  {name}: no backup, using firmware factory default ({name}Default)");
        return d;
    }

    // ------------------------------------------------------------------ setup mode prep / restart

    public void PrepareForSetupMode(Action<string> log)
    {
        if (!KeysExist) CreateKeys(log);
        if (!BackupExists) BackupFirmwareKeys(log);
        string sys = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
        var r = RunTool("manage-bde.exe", $"-protectors -disable {sys} -RebootCount 3");
        log(r.ExitCode == 0
            ? $"BitLocker on {sys} suspended for 3 restarts (prevents a recovery-key prompt after the BIOS change)."
            : $"BitLocker not suspended (probably not enabled on {sys}): {FirstLine(r.Output)}");
    }

    public void RestartIntoFirmware(Action<string> log)
    {
        PrepareForSetupMode(log);
        var r = RunTool("shutdown.exe", "/r /fw /t 10");
        if (r.ExitCode != 0) throw new InvalidOperationException("Could not restart into the BIOS automatically: " + FirstLine(r.Output) + ". Restart manually and press the BIOS key at power-on.");
        log("Restarting into the BIOS in 10 seconds...");
    }

    // ------------------------------------------------------------------ enroll

    public void EnrollKeys(Action<string> log)
    {
        if (!KeysExist) throw new InvalidOperationException("Create the keys first.");
        if (UefiFirmware.ReadByte("SetupMode") != 1)
            throw new InvalidOperationException("The laptop is not in Setup Mode. In the BIOS choose Security > Secure Boot > Reset to Setup Mode, save, boot Windows, then try again.");

        using var pk = LoadKey("PK");
        using var kek = LoadKey("KEK");
        using var dbKey = LoadKey("db");
        Guid owner = OwnerGuid;

        log("Collecting the laptop's existing keys (Microsoft + manufacturer)...");
        byte[] oldDb = ExistingKeys("db", log) ?? Array.Empty<byte>();
        byte[] oldKek = ExistingKeys("KEK", log) ?? Array.Empty<byte>();
        byte[]? oldDbx = ExistingKeys("dbx", log);

        int ms = CountMicrosoft(oldDb);
        if (ms == 0)
            throw new InvalidOperationException(
                "No Microsoft certificates were found to keep. Installing only your own keys can stop the screen or other firmware " +
                "from loading at power-on, so HackWizard refuses. In the BIOS choose 'Restore Factory Keys', boot Windows, " +
                "open the Secure Boot step and click 'Back up BIOS keys', then repeat the Setup Mode restart.");

        byte[] newDb = Concat(StripOurs(oldDb, dbKey), Esl.X509(dbKey.RawData, owner));
        byte[] newKek = Concat(StripOurs(oldKek, kek), Esl.X509(kek.RawData, owner));
        byte[] newPk = Esl.X509(pk.RawData, owner);
        DateTime now = DateTime.UtcNow;

        // PK must be last: writing it leaves Setup Mode and locks everything.
        if (oldDbx is { Length: > 0 }) Write("dbx", oldDbx, kek, now, log);
        Write("db", newDb, kek, now, log);
        Write("KEK", newKek, pk, now, log);
        Write("PK", newPk, pk, now, log);

        var st = GetStatus();
        if (!st.FullyEnrolled) throw new InvalidOperationException("The firmware accepted the writes but the keys did not read back correctly. In the BIOS choose 'Restore Factory Keys' and try again.");
        log($"Done. Your keys + {ms} Microsoft certificate(s) are installed. Setup Mode is now {(st.SetupMode ? "ON (unexpected)" : "OFF")}.");
    }

    private static byte[] StripOurs(byte[] blob, X509Certificate2 ours)
    {
        var keep = new List<byte[]>();
        int p = 0;
        while (p + 28 <= blob.Length)
        {
            int listSize = BitConverter.ToInt32(blob, p + 16);
            if (listSize < 28 || p + listSize > blob.Length) break;
            var one = blob.AsSpan(p, listSize).ToArray();
            if (!Esl.ContainsCert(one, ours.RawData)) keep.Add(one);
            p += listSize;
        }
        return Concat(keep.ToArray());
    }

    private static void Write(string name, byte[] data, X509Certificate2 signer, DateTime utc, Action<string> log, bool append = false)
    {
        uint attrs = AuthenticatedVariable.SecureBootAttrs | (append ? AuthenticatedVariable.AppendWrite : 0);
        var payload = AuthenticatedVariable.Build(name, UefiFirmware.VendorFor(name), attrs, utc, data, signer);
        UefiFirmware.Write(name, payload, attrs);
        log($"  wrote {name} ({Esl.Parse(data).Count} entries, signed by {signer.GetNameInfo(X509NameType.SimpleName, false)})");
    }

    public string TrustFileByHash(string path, Action<string> log)
    {
        if (!GetStatus().OurKekEnrolled) throw new InvalidOperationException("Your keys must be installed in the BIOS first.");
        byte[] img = Authenticode.ExtractX64Slice(File.ReadAllBytes(path));
        byte[] hash = Authenticode.FirmwareHash(img);
        if (Esl.Parse(UefiFirmware.Read("db")).Any(e => e.Type == Esl.CertSha256 && e.Data.AsSpan().SequenceEqual(hash)))
        {
            log("That file is already trusted.");
            return Convert.ToHexString(hash);
        }
        using var kek = LoadKey("KEK");
        Write("db", Esl.Sha256(new[] { hash }, OwnerGuid), kek, DateTime.UtcNow, log, append: true);
        log($"Trusted {Path.GetFileName(path)} (SHA-256 {Convert.ToHexString(hash)}).");
        return Convert.ToHexString(hash);
    }

    // ------------------------------------------------------------------ signing

    /// <summary>Finds the EFI folder (the one containing OC\OpenCore.efi) anywhere under a folder.</summary>
    public static string? FindEfiRoot(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        var oc = Directory.EnumerateFiles(folder, "OpenCore.efi", SearchOption.AllDirectories)
                          .FirstOrDefault(f => string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), "OC", StringComparison.OrdinalIgnoreCase));
        return oc == null ? null : Path.GetDirectoryName(Path.GetDirectoryName(oc));
    }

    public List<SignResult> SignEfiFolder(string efiRoot, Action<string> log)
    {
        if (!Directory.Exists(efiRoot)) throw new DirectoryNotFoundException(efiRoot);
        if (!File.Exists(Path.Combine(efiRoot, "OC", "OpenCore.efi")))
            throw new InvalidOperationException("Not an OpenCore EFI folder (EFI\\OC\\OpenCore.efi not found).");
        using var db = LoadKey("db");

        string backup = Path.Combine(UnsignedDir, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        var results = new List<SignResult>();
        var files = Directory.EnumerateFiles(efiRoot, "*.efi", SearchOption.AllDirectories)
                             .Where(f => !f.Contains(Path.DirectorySeparatorChar + "Resources" + Path.DirectorySeparatorChar)).ToList();
        log($"Signing {files.Count} EFI file(s) in {efiRoot} ...");

        foreach (var file in files)
        {
            string rel = Path.GetRelativePath(efiRoot, file);
            try
            {
                byte[] original = File.ReadAllBytes(file);
                PeLayout.Parse(original);
                var dest = Path.Combine(backup, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.WriteAllBytes(dest, original);

                byte[] signed = Authenticode.Sign(original, db);
                if (!Authenticode.VerifyEmbedded(signed, db, out var why)) throw new InvalidOperationException("self-check failed: " + why);

                string tmp = file + ".hwtmp";
                File.WriteAllBytes(tmp, signed);
                File.Move(tmp, file, overwrite: true);

                byte[] back = File.ReadAllBytes(file);
                if (!back.AsSpan().SequenceEqual(signed)) throw new IOException("read-back mismatch; the disk may be faulty");
                bool sameHash = Authenticode.WindowsHash(back).AsSpan().SequenceEqual(Authenticode.FirmwareHash(back));
                string note = sameHash ? WinTrust.Check(file) : "OK (unusual section layout; firmware hash used, Windows check skipped)";
                results.Add(new SignResult(rel, true, note));
                log($"  ✔ {rel}  [{note}]");
            }
            catch (Exception ex)
            {
                results.Add(new SignResult(rel, false, ex.Message));
                log($"  ✖ {rel}: {ex.Message}");
            }
        }
        log($"Unsigned originals backed up to {backup}");
        log(results.All(r => r.Ok) ? "All files signed and verified." : "Some files failed - see above.");
        return results;
    }

    public List<SignResult> VerifyEfiFolder(string efiRoot, Action<string> log)
    {
        using var db = LoadKey("db");
        var results = new List<SignResult>();
        foreach (var file in Directory.EnumerateFiles(efiRoot, "*.efi", SearchOption.AllDirectories)
                                      .Where(f => !f.Contains(Path.DirectorySeparatorChar + "Resources" + Path.DirectorySeparatorChar)))
        {
            string rel = Path.GetRelativePath(efiRoot, file);
            try
            {
                bool ok = Authenticode.VerifyEmbedded(File.ReadAllBytes(file), db, out var why);
                results.Add(new SignResult(rel, ok, why));
                log($"  {(ok ? "✔" : "✖")} {rel}: {why}");
            }
            catch (Exception ex) { results.Add(new SignResult(rel, false, ex.Message)); log($"  ✖ {rel}: {ex.Message}"); }
        }
        return results;
    }

    // ------------------------------------------------------------------ config.plist

    /// <summary>Checks/fixes every OpenCore config*.plist under a folder (config.plist and config-release.plist).
    /// Returns the problems that are still left after fixing.</summary>
    public List<string> CheckAllConfigs(string folder, bool fix, Action<string> log)
    {
        var left = new List<string>();
        var files = Directory.EnumerateFiles(folder, "config*.plist", SearchOption.AllDirectories).ToList();
        if (files.Count == 0) { left.Add("No config.plist found."); log("config.plist: not found."); }
        foreach (var f in files) left.AddRange(CheckPlist(f, fix, log));
        return left;
    }

    public List<string> CheckPlist(string path, bool fix, Action<string> log)
    {
        var left = new List<string>();
        string name = Path.GetFileName(path);
        var doc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
        var security = DictValue(DictValue(doc.Root?.Element("dict"), "Misc"), "Security");
        if (security == null) { log($"{name}: no Misc > Security section - skipped."); return left; }

        bool changed = false;
        var sbm = DictValue(security, "SecureBootModel");
        if (sbm == null || sbm.Value == "Disabled")
        {
            if (fix && sbm != null) { sbm.Value = "Default"; changed = true; }
            else left.Add($"{name}: Misc > Security > SecureBootModel must be 'Default' for Secure Boot.");
        }
        var dmg = DictValue(security, "DmgLoading");
        if (dmg != null && dmg.Value == "Any")
        {
            if (fix) { dmg.Value = "Signed"; changed = true; }
            else left.Add($"{name}: Misc > Security > DmgLoading must be 'Signed'.");
        }
        var vault = DictValue(security, "Vault");
        if (vault != null && vault.Value == "Secure")
            left.Add($"{name}: Misc > Security > Vault is 'Secure'; signing breaks a vault. Set Vault to 'Optional'.");

        if (changed)
        {
            File.Copy(path, path + ".before-secureboot.bak", overwrite: true);
            doc.Save(path);
            log($"{name}: set SecureBootModel=Default and DmgLoading=Signed for Secure Boot.");
        }
        else if (left.Count == 0) log($"{name}: Secure Boot settings OK.");
        foreach (var l in left) log(l);
        return left;
    }

    private static XElement? DictValue(XElement? dict, string key) =>
        dict?.Elements("key").FirstOrDefault(e => e.Value == key)?.ElementsAfterSelf().FirstOrDefault();

    // ------------------------------------------------------------------ export

    public string ExportKeys(string destinationFolder, Action<string> log)
    {
        string dest = Path.Combine(destinationFolder, "HackWizard-SecureBoot-Keys-" + DateTime.Now.ToString("yyyyMMdd"));
        Directory.CreateDirectory(dest);
        foreach (var f in Directory.GetFiles(KeysDir)) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
        if (Directory.Exists(BackupDir))
        {
            Directory.CreateDirectory(Path.Combine(dest, "firmware-backup"));
            foreach (var f in Directory.GetFiles(BackupDir)) File.Copy(f, Path.Combine(dest, "firmware-backup", Path.GetFileName(f)), true);
        }
        log($"Keys copied to {dest}. Keep them private: anyone with db.pfx can sign files your laptop will trust.");
        return dest;
    }

    // ------------------------------------------------------------------ helpers

    private static byte[] Concat(params byte[][] parts)
    {
        var o = new byte[parts.Sum(p => p.Length)];
        int i = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, o, i, p.Length); i += p.Length; }
        return o;
    }

    private static string FirstLine(string s) => s.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

    private static (int ExitCode, string Output) RunTool(string exe, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), args)
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(60_000);
            return (p.ExitCode, o);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }
}

/// <summary>Asks Windows (WinVerifyTrust) to check a signed EFI file: an independent second opinion.</summary>
internal static class WinTrust
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtFileInfo { public uint cbStruct; public string path; public IntPtr hFile; public IntPtr known; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtData
    {
        public uint cbStruct; public IntPtr policy; public IntPtr sip; public uint ui; public uint revocation;
        public uint unionChoice; public IntPtr file; public uint stateAction; public IntPtr state; public IntPtr url;
        public uint provFlags; public uint uiContext; public IntPtr sigSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WtData data);

    public static string Check(string path)
    {
        string r = Run(path);
        if (r.StartsWith("unsupported", StringComparison.Ordinal))
        {
            string tmp = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".exe");
            File.Copy(path, tmp);
            try { r = Run(tmp); } finally { File.Delete(tmp); }
        }
        if (r.StartsWith("BAD", StringComparison.Ordinal)) throw new InvalidOperationException("Windows reports the signature is broken: " + r);
        return r;
    }

    private static string Run(string path)
    {
        var fi = new WtFileInfo { cbStruct = (uint)Marshal.SizeOf<WtFileInfo>(), path = path };
        IntPtr pFi = Marshal.AllocHGlobal(Marshal.SizeOf<WtFileInfo>());
        try
        {
            Marshal.StructureToPtr(fi, pFi, false);
            var d = new WtData { cbStruct = (uint)Marshal.SizeOf<WtData>(), ui = 2, unionChoice = 1, file = pFi, stateAction = 1, provFlags = 0x10 | 0x1000 };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            int hr = WinVerifyTrust(new IntPtr(-1), ref action, ref d);
            d.stateAction = 2;
            WinVerifyTrust(new IntPtr(-1), ref action, ref d);
            return unchecked((uint)hr) switch
            {
                0 => "Windows: valid",
                0x800B0109 or 0x800B010A or 0x800B0101 => "Windows: signature valid (own key, not a public CA - expected)",
                0x80096010 => "BAD: digest mismatch",
                0x80096004 or 0x80096005 => "BAD: signature invalid",
                0x800B0100 => "BAD: no signature found",
                0x800B0003 => "unsupported file type",
                var x => $"Windows check inconclusive (0x{x:X8})",
            };
        }
        finally
        {
            Marshal.DestroyStructure<WtFileInfo>(pFi);
            Marshal.FreeHGlobal(pFi);
        }
    }
}
