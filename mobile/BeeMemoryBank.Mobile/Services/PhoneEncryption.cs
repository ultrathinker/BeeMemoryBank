using BeeMemoryBank.Busy;
using BeeMemoryBank.Mobile.Controls;

namespace BeeMemoryBank.Mobile.Services;

/// <summary>
/// The phone's database encrypted when it is owed (<see cref="PhoneSealing"/>): right after a create or a join, and at the next sign-in when
/// that was cut short (the iPhone's AppFlow.EncryptThenShowMainAsync, same rules). Behind the busy pop-up with the screen kept on; a failure
/// is written to the app's log file and returned, to be said over the screen the person lands on. An ordinary sign-in passes straight through.
/// </summary>
public sealed class PhoneEncryption(PhoneSealing sealing)
{
    private Task _running = Task.CompletedTask;

    /// <summary>Does what is owed. The reason to tell the person when it could not be done, otherwise null.</summary>
    public async Task<string?> RunIfOwedAsync()
    {
        await _running;   // one at a time
        if (!sealing.IsOwed) return null;
        string? problem = null;
        _running = BusyAction.RunAsync(null, async busy =>
        {
            DeviceDisplay.Current.KeepScreenOn = true;
            try
            {
                var run = sealing.SealOwedAsync();
                while (!run.IsCompleted)
                {
                    if (sealing.Progress is { } p) busy.Report(p.Done, p.Step);
                    await Task.WhenAny(run, Task.Delay(400));
                }
                await run;
            }
            catch (PhoneSealingException ex)
            {
                problem = ex.Code == PhoneSealingException.OldNetwork
                    ? AppStrings.Get("AutoEncryptOldNetwork")
                    : AppStrings.Format("AutoEncryptFailed", ex.Message);
                NoteFailure(ex.Code + ": " + ex.Message);
            }
            finally
            {
                DeviceDisplay.Current.KeepScreenOn = false;
            }
        }, new BusyOptions
        {
            Long = true,
            Title = AppStrings.Get("AutoEncryptTitle"),
            Message = AppStrings.Get("AutoEncryptMessage"),
            Result = (ok, text) =>
            {
                if (ok) return;
                // This path is a failure that is NOT a PhoneSealingException with our own text: the dialog says our own calm sentence,
                // never the raw exception text; the detail goes to the app's log file.
                problem = AppStrings.Format("AutoEncryptFailed", AppStrings.Get("AutoEncryptFailedReason"));
                NoteFailure(text);
            },
        });
        await _running;
        return problem;
    }

    /// <summary>The reason <see cref="RunIfOwedAsync"/> gave, in a dialog over the page that is shown now.</summary>
    public static async Task SayAsync(string? problem)
    {
        if (problem is not null && Shell.Current?.CurrentPage is { } page)
            await AppDialog.AlertAsync(page, AppStrings.Get("AutoEncryptTitle"), problem);
    }

    /// <summary>The last reason the database could not be encrypted, beside the vault folder (no note text, no key, no password).</summary>
    private static void NoteFailure(string reason)
    {
        System.Diagnostics.Debug.WriteLine("Phone database encryption failed: " + reason);
        try
        {
            File.WriteAllText(Path.Combine(FileSystem.AppDataDirectory, "encrypt-last-error.txt"),
                DateTime.UtcNow.ToString("O") + " " + reason + System.Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a diagnostic: the dialog has said it already.
        }
    }
}
