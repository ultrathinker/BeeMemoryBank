using BeeMemoryBank.Busy;
using BeeMemoryBank.FullIos.Controls;
using BeeMemoryBank.FullIos.Services;

namespace BeeMemoryBank.FullIos.Pages;

/// <summary>A new memory bank on this phone: a name, the master password twice; then the recovery key, once.</summary>
public partial class CreateVaultPage : ContentPage
{
    private readonly FullVault _vault;
    private readonly AppFlow _flow;

    public CreateVaultPage(FullVault vault, AppFlow flow)
    {
        InitializeComponent();
        GateScroll.Attach(GateViewer, GateRoot);
        // The card carries the title; the gate's header shows only the back button.
        _vault = vault;
        _flow = flow;
        NameEntry.Text = FullVault.NodeName(null, DeviceInfo.Current.Name);
    }

    private async void OnCreate(object? sender, EventArgs e)
    {
        ErrorLabel.IsVisible = false;
        var problem = FullVault.CheckNewPassword(PasswordEntry.Text, RepeatEntry.Text);
        if (problem is not null)
        {
            ShowError(problem);
            return;
        }

        var name = FullVault.NodeName(NameEntry.Text, DeviceInfo.Current.Name);
        var password = PasswordEntry.Text!;
        var passwordHint = (HintEntry.Text ?? "").Trim();
        if (BeeMemoryBank.Core.Services.PasswordHintPolicy.Validate(passwordHint, password, name) is { } hintProblem)
        {
            ShowError(hintProblem);
            return;
        }
        var window = AppFlow.CurrentWindow;
        // A long operation (BMB-311): the one busy helper puts up the "please wait" pop-up, so Create cannot be tapped twice; the whole error
        // is written under the button when it fails.
        string? recoveryKey = null;
        var ran = await BusyAction.RunAsync(sender as Button, async () =>
        {
            // Off the main thread: the Argon2id derivations take seconds on a phone and the screen must keep moving.
            // Both fields are emptied whatever the creation ends in (SecretFields), not just when it works.
            recoveryKey = await SecretFields.RunAsync(
                () => Task.Run(() => _vault.CreateAsync(name, password, passwordHint)), () => PasswordEntry.Text = "", () => RepeatEntry.Text = "");
        }, new BusyOptions
        {
            Long = true,
            Title = AppStrings.Get("CreateBusyTitle"),
            Message = AppStrings.Get("CreateBusyMessage"),
            ResultLabel = ErrorLabel,
        });
        if (!ran || recoveryKey is null) return;
        // The window went away during the creation: neither the key, which is a secret, nor the notes go to the next one. The database
        // is encrypted now if the vault is still open, at the next sign-in otherwise; another recovery key is made in Settings.
        if (AppFlow.IsGone(window)) await _flow.EncryptThenShowMainAsync(window);
        else _flow.ShowRecoveryKey(recoveryKey, firstTime: true);
    }

    private void ShowError(string text)
    {
        ErrorLabel.Text = text;
        ErrorLabel.IsVisible = true;
    }

#if DEBUG || BMB_E2E
    /// <summary>The end-to-end check creates a vault through the page: the fields filled, the button's own handler run.</summary>
    internal void TapForE2E(string name, string password, string hint)
    {
        NameEntry.Text = name;
        PasswordEntry.Text = RepeatEntry.Text = password;
        HintEntry.Text = hint;
        OnCreate(null, EventArgs.Empty);
    }
#endif
}
