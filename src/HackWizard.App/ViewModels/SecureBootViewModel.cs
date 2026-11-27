using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using HackWizard.App.Services;
using HackWizard.Core.SecureBoot;

namespace HackWizard.App.ViewModels;

/// <summary>
/// Optional step between "Build the OpenCore EFI" and "Write the USB drive": signs the built EFI with the user's own
/// Secure Boot keys (so the USB boots with Secure Boot ON) and installs those keys in the firmware.
/// Turned off by default: then this step does nothing and the BIOS guide stays exactly as before.
/// </summary>
public sealed class SecureBootViewModel : StepViewModel
{
    private static readonly SecureBootService Svc = new();
    private object? _signedBuild;
    private SecureBootStatus? _fw;

    public SecureBootViewModel(WizardContext ctx) : base(ctx)
    {
        SignCommand = new AsyncRelayCommand(SignAsync);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        BackupBiosKeysCommand = new AsyncRelayCommand(BackupBiosKeysAsync);
        RestartToBiosCommand = new AsyncRelayCommand(RestartToBiosAsync);
        EnrollCommand = new AsyncRelayCommand(EnrollAsync);
        TrustCommand = new AsyncRelayCommand(TrustAsync);
        ExportKeysCommand = new AsyncRelayCommand(ExportKeysAsync);
        OpenFolderCommand = new RelayCommand(() => Ctx.Dialogs.OpenPath(Svc.Root));
    }

    public override string Title => "8. Secure Boot (optional)";
    public override string Explanation =>
        "Leave this off to boot the USB with Secure Boot disabled in the BIOS (the usual method). Turn it on if you can't or don't want to disable Secure Boot: " +
        "HackWizard creates your own Secure Boot keys, signs every OpenCore file in the EFI, and later installs your keys in the BIOS next to the Microsoft and " +
        "manufacturer keys. Nothing is sent anywhere; the keys stay on this PC.";

    public AsyncRelayCommand SignCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand BackupBiosKeysCommand { get; }
    public AsyncRelayCommand RestartToBiosCommand { get; }
    public AsyncRelayCommand EnrollCommand { get; }
    public AsyncRelayCommand TrustCommand { get; }
    public AsyncRelayCommand ExportKeysCommand { get; }
    public RelayCommand OpenFolderCommand { get; }

    // ---------------------------------------------------------------- shared with the BIOS and final steps

    /// <summary>true when the user chose to keep Secure Boot on (remembered across restarts).</summary>
    public static bool KeepSecureBootOn => Svc.Enabled;

    /// <summary>The BIOS step hides "Secure Boot: Disabled" rows when Secure Boot stays on.</summary>
    public static bool HideFromBiosGuide(string? text) =>
        KeepSecureBootOn && text != null &&
        (text.Contains("Secure Boot", StringComparison.OrdinalIgnoreCase) || text.Contains("SecureBoot", StringComparison.OrdinalIgnoreCase));

    /// <summary>Extra text for checklist item 3 on the final step.</summary>
    public static string FinalChecklistNote
    {
        get
        {
            if (!KeepSecureBootOn) return "";
            var s = Svc.GetStatus();
            return s.FullyEnrolled
                ? " Leave Secure Boot ON: your keys are already installed."
                : " Secure Boot: leave it ON, and also choose Security > Secure Boot > 'Reset to Setup Mode'. Save, start Windows, open HackWizard: " +
                  "it offers to install your keys straight away. Then restart and boot the USB.";
        }
    }

    /// <summary>Called once at start-up: if the PC came back in Setup Mode, offer to install the keys right away.</summary>
    public static void OfferPendingEnrollment(WizardContext ctx)
    {
        Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(async () =>
        {
            try
            {
                if (!Svc.Enabled || !Svc.KeysExist) return;
                var s = await Task.Run(() => Svc.GetStatus());
                if (!s.SetupMode || s.FullyEnrolled) return;
                if (!ctx.Dialogs.Confirm("Install Secure Boot keys?",
                        "The BIOS is in Setup Mode, ready for your Secure Boot keys.\n\n" +
                        "HackWizard will put back the Microsoft and manufacturer keys it saved earlier and add your own keys. " +
                        "If anything goes wrong, BIOS > Security > Secure Boot > 'Restore Factory Keys' undoes it.\n\nInstall the keys now?"))
                    return;
                var log = new List<string>();
                await Task.Run(() => Svc.EnrollKeys(log.Add));
                Serilog.Log.Information("Secure Boot keys installed: {Log}", string.Join(" | ", log));
                ctx.Dialogs.Info("Secure Boot keys installed",
                    "Your keys are installed and Secure Boot is locked again.\n\nRestart, press the boot-menu key and choose the HackWizard USB. " +
                    "Leave Secure Boot ON in the BIOS.");
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "Installing Secure Boot keys at start-up failed");
                ctx.Dialogs.Error("Secure Boot keys not installed", ex.Message + "\n\nOpen the Secure Boot step and click 'Install keys now' to try again.");
            }
        }));
    }

    // ---------------------------------------------------------------- state

    public bool Enabled
    {
        get => Svc.Enabled;
        set
        {
            if (Svc.Enabled == value) return;
            Svc.Enabled = value;
            OnPropertyChanged(nameof(Enabled));
            Ctx.LastUsbResult = null;  // the USB must be (re)written with the matching files
            if (value && Ctx.Build != null && !IsBusy) _ = SignAsync();
            UpdateTexts();
            RaiseState();
        }
    }

    private string _log = "";
    public string LogText { get => _log; private set => SetProperty(ref _log, value); }

    public string FirmwareText =>
        _fw is not { } s ? "Reading…" :
        !s.IsUefi ? "This PC is not booted in UEFI mode." :
        $"Secure Boot: {(s.SecureBootOn ? "ON" : "off")}      Setup Mode: {(s.SetupMode ? "YES" : "no")}      " +
        $"Keys created: {(s.KeysCreated ? "yes" : "no")}      BIOS keys backed up: {(s.BackupTaken ? "yes" : "no")}\n" +
        $"Your keys in BIOS: {(s.FullyEnrolled ? "installed" : s.OurPkEnrolled || s.OurKekEnrolled || s.OurDbEnrolled ? "partly" : "not yet")}      " +
        $"Microsoft certificates in BIOS: {s.MicrosoftCertsInDb}" + (s.Error != null ? $"\nNote: {s.Error}" : "");

    public string EfiText =>
        !Enabled ? "" :
        Ctx.Build == null ? "Build the EFI first (step 7)." :
        ReferenceEquals(_signedBuild, Ctx.Build) ? "✔ The EFI from step 7 is signed with your key. The next step writes these signed files to the USB." :
        "The EFI from step 7 is not signed yet.";

    public string NextSteps =>
        !Enabled ? "Secure Boot signing is off. Click Next and disable Secure Boot in the BIOS step as usual." :
        _fw is { FullyEnrolled: true }
            ? "Your keys are already installed in this BIOS. Write the USB in the next step and leave Secure Boot ON."
            : "After writing the USB: on the last step click 'Restart into BIOS', make the BIOS changes, and also choose " +
              "Security > Secure Boot > 'Reset to Setup Mode'. Save and start Windows; open HackWizard and it installs your keys " +
              "automatically. Or do it now with 'Restart into BIOS for keys' below (the wizard restarts from step 1 afterwards, downloads are cached).";

    public bool CanEnroll => _fw is { SetupMode: true, KeysCreated: true };
    public bool CanTrust => _fw is { OurKekEnrolled: true, SetupMode: false };

    public override bool CanProceed => !Enabled || (Ctx.Build != null && ReferenceEquals(_signedBuild, Ctx.Build));

    public override async Task OnEnterAsync()
    {
        await RefreshAsync();
        if (Enabled && Ctx.Build != null && !ReferenceEquals(_signedBuild, Ctx.Build)) await SignAsync();
    }

    private void Append(string line) =>
        Application.Current.Dispatcher.Invoke(() => LogText += $"[{DateTime.Now:HH:mm:ss}] {line}\n");

    private void UpdateTexts()
    {
        foreach (var p in new[] { nameof(FirmwareText), nameof(EfiText), nameof(NextSteps), nameof(CanEnroll), nameof(CanTrust) }) OnPropertyChanged(p);
    }

    private async Task RefreshAsync()
    {
        _fw = await Task.Run(() => Svc.GetStatus());
        UpdateTexts();
        RaiseState();
    }

    // ---------------------------------------------------------------- actions

    private Task SignAsync() => RunGuarded("Signing the EFI for Secure Boot", async ct =>
    {
        var build = Ctx.Build ?? throw new InvalidOperationException("Build the EFI first (step 7).");
        _signedBuild = null;
        await Task.Run(() =>
        {
            if (!Svc.KeysExist) Svc.CreateKeys(Append);
            if (!Svc.BackupExists && UefiFirmware.IsUefi && UefiFirmware.ReadByte("SetupMode") != 1) Svc.BackupFirmwareKeys(Append);
            var efi = SecureBootService.FindEfiRoot(build.StagingDir)
                      ?? throw new InvalidOperationException($"No EFI\\OC\\OpenCore.efi found in {build.StagingDir}. Click Rebuild in step 7.");
            var left = Svc.CheckAllConfigs(build.StagingDir, fix: true, Append);
            if (left.Count > 0) throw new InvalidOperationException("config.plist isn't ready for Secure Boot:\n• " + string.Join("\n• ", left));
            var results = Svc.SignEfiFolder(efi, Append);
            if (results.Count == 0) throw new InvalidOperationException("No .efi files were found to sign.");
            var bad = results.Where(r => !r.Ok).ToList();
            if (bad.Count > 0) throw new InvalidOperationException($"{bad.Count} file(s) could not be signed: " + string.Join(", ", bad.Select(b => b.File)));
        }, ct);
        _signedBuild = build;
        Ctx.LastUsbResult = null;
        Status = "EFI signed and verified. Click Next to write it to the USB.";
        _fw = await Task.Run(() => Svc.GetStatus(), ct);
        UpdateTexts();
    });

    private Task BackupBiosKeysAsync() => RunGuarded("Backing up the BIOS keys", async ct =>
    {
        await Task.Run(() => Svc.BackupFirmwareKeys(Append), ct);
        await RefreshAsync();
        Status = "BIOS keys backed up.";
    });

    private async Task RestartToBiosAsync()
    {
        if (!Ctx.Dialogs.Confirm("Restart into BIOS for keys?",
                "HackWizard will suspend BitLocker for 3 restarts and restart into the BIOS in 10 seconds.\n\n" +
                "In the BIOS: Security > Secure Boot > 'Reset to Setup Mode' (leave Secure Boot ON), then F10 to save.\n" +
                "Start Windows and open HackWizard: it offers to install your keys straight away.\n\n" +
                "The wizard starts again from step 1 afterwards (downloads and your USB map are kept). Continue?", dangerous: true))
            return;
        await RunGuarded("Preparing to restart into the BIOS", async ct => await Task.Run(() => Svc.RestartIntoFirmware(Append), ct));
    }

    private async Task EnrollAsync()
    {
        if (!Ctx.Dialogs.Confirm("Install Secure Boot keys?",
                "HackWizard will put back the saved Microsoft and manufacturer keys and add your own keys. Your PK is written last, which locks Secure Boot again.\n\n" +
                "Undo at any time: BIOS > Security > Secure Boot > 'Restore Factory Keys'.\n\nContinue?", dangerous: true))
            return;
        await RunGuarded("Installing Secure Boot keys", async ct =>
        {
            await Task.Run(() => Svc.EnrollKeys(Append), ct);
            await RefreshAsync();
            Status = "Keys installed. Leave Secure Boot ON.";
        });
    }

    private async Task TrustAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose the .efi file to trust", Filter = "EFI files (*.efi)|*.efi|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        var file = dlg.FileName;
        if (!Ctx.Dialogs.Confirm("Trust this file?", $"Add {Path.GetFileName(file)} to the BIOS's list of trusted files?\nOnly do this for files from HackWizard or Apple.")) return;
        await RunGuarded("Trusting file", async ct => await Task.Run(() => Svc.TrustFileByHash(file, Append), ct));
    }

    private async Task ExportKeysAsync()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Where should HackWizard copy your Secure Boot keys? (e.g. a second USB stick)" };
        if (dlg.ShowDialog() != true) return;
        var dest = dlg.FolderName;
        await RunGuarded("Backing up your keys", async ct =>
        {
            var path = await Task.Run(() => Svc.ExportKeys(dest, Append), ct);
            Status = "Keys copied to " + path;
        });
    }
}
