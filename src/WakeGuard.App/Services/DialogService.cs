using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using WakeGuard.App.Views;
using WakeGuard.Core.Models;
using WakeGuard.Core.Storage;

namespace WakeGuard.App.Services;

public sealed record ManualOverrideInput(
    CallerType CallerType,
    string ExactCallerName,
    PowerRequestTypeFlags Flags,
    string? Note);

/// <summary>
/// Centralizes Avalonia async modal/modeless dialogs, StorageProvider file pickers,
/// TopLevel clipboard copies, and non-activating bottom-right toast alerts.
/// </summary>
public sealed class DialogService
{
    public const string SkipBlockUnblockConfirmKey = "skip_block_unblock_confirmation";

    private readonly WakeGuardStore _store;

    public DialogService(WakeGuardStore store)
    {
        _store = store;
    }

    private Window? _primaryWindow;

    /// <summary>
    /// The window dialogs are parented to: the Settings window while it is the visible, active one (most actions
    /// start there), otherwise the dashboard window. Setting it sets the dashboard window.
    /// </summary>
    public Window? PrimaryWindow
    {
        get => SettingsWindow is { IsVisible: true, IsActive: true } settings ? settings : _primaryWindow ?? SettingsWindow;
        set => _primaryWindow = value;
    }

    public Window? SettingsWindow { get; set; }

    /// <summary>
    /// Optional passive in-app feedback callback (e.g. MainWindow status banner) used instead of floating popup toasts.
    /// </summary>
    public Action<string, bool>? PassiveNoticeSink { get; set; }

    public bool IsBlockUnblockConfirmationSkipped() =>
        string.Equals(_store.GetAppSetting(SkipBlockUnblockConfirmKey), "true", StringComparison.OrdinalIgnoreCase);

    public async Task<bool> CopyToClipboardAsync(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            var topLevel = PrimaryWindow is not null ? TopLevel.GetTopLevel(PrimaryWindow) : null;
            if (topLevel?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    public async Task<string?> PickOpenJsonFileAsync(string title)
    {
        if (PrimaryWindow is not { } owner)
        {
            return null;
        }

        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("JSON files") { Patterns = ["*.json"] },
                new FilePickerFileType("All files") { Patterns = ["*.*"] }
            ]
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string extension, string filterLabel)
    {
        if (PrimaryWindow is not { } owner)
        {
            return null;
        }

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = extension,
            FileTypeChoices =
            [
                new FilePickerFileType(filterLabel) { Patterns = [$"*.{extension}"] },
                new FilePickerFileType("All files") { Patterns = ["*.*"] }
            ]
        });

        return file?.TryGetLocalPath();
    }

    public async Task ShowAlertAsync(string title, string message, bool isError = false)
    {
        var dlg = new AlertDialog(title, message, isError);
        await ShowDialogSafeAsync<object?>(dlg);
    }

    public async Task<bool> ConfirmWriteCommandsAsync(
        string header,
        string description,
        IReadOnlyList<string> commandLines,
        bool isStandardBlockOrUnblock,
        bool isExternalOverride = false,
        string? extraWarning = null,
        string confirmButtonText = "Execute")
    {
        if (isStandardBlockOrUnblock && !isExternalOverride && IsBlockUnblockConfirmationSkipped())
        {
            return true;
        }

        var warning = extraWarning;
        if (isExternalOverride && string.IsNullOrWhiteSpace(warning))
        {
            warning = "This override was created externally outside WakeGuard. Confirm you intentionally want to modify or remove it.";
        }

        var dlg = new WriteConfirmationDialog(
            header,
            description,
            commandLines,
            allowSkipFuturePrompts: isStandardBlockOrUnblock && !isExternalOverride,
            warningText: warning,
            confirmButtonText: confirmButtonText);

        var accepted = await ShowDialogSafeAsync<bool>(dlg);
        if (accepted && isStandardBlockOrUnblock && !isExternalOverride && dlg.DontAskAgainChecked)
        {
            _store.SetAppSetting(SkipBlockUnblockConfirmKey, "true", DateTimeOffset.UtcNow);
        }

        return accepted;
    }

    public async Task<(bool Confirmed, bool OptionChecked)> ConfirmDestructiveActionAsync(
        string title,
        string header,
        string description,
        string confirmButtonText,
        bool isDestructive,
        string? detailsNote = null,
        string? checkboxLabel = null,
        bool checkboxDefault = true)
    {
        var dlg = new DestructiveConfirmationDialog(
            title,
            header,
            description,
            confirmButtonText,
            isDestructive,
            detailsNote,
            checkboxLabel,
            checkboxDefault);

        var accepted = await ShowDialogSafeAsync<bool>(dlg);
        return (accepted, dlg.IsOptionChecked);
    }

    public async Task<PowerRequestTypeFlags?> PromptEditRequestTypesAsync(
        string title,
        PowerRequestTypeFlags preCheckedFlags)
    {
        var dlg = new EditRequestTypesDialog(title, preCheckedFlags);
        var ok = await ShowDialogSafeAsync<bool>(dlg);
        return ok ? dlg.SelectedFlags : null;
    }

    public async Task<ManualOverrideInput?> PromptAddManualOverrideAsync()
    {
        var dlg = new AddManualOverrideDialog();
        var ok = await ShowDialogSafeAsync<bool>(dlg);
        if (!ok)
        {
            return null;
        }

        return new ManualOverrideInput(
            dlg.SelectedCallerType,
            dlg.ExactCallerName,
            dlg.SelectedFlags,
            dlg.NoteText);
    }

    public void ShowInfoBannerNotice(string title, string headline, string details)
    {
        var summary = string.IsNullOrWhiteSpace(title) ? headline : $"{title}: {headline}";
        if (!string.IsNullOrWhiteSpace(details))
        {
            summary = $"{summary} — {details}";
        }

        if (PassiveNoticeSink is { } sink)
        {
            Dispatcher.UIThread.Post(() => sink(summary, false));
        }
    }

    private async Task<T?> ShowDialogSafeAsync<T>(Window dialog)
    {
        if (PrimaryWindow is { IsVisible: true } owner)
        {
            return await dialog.ShowDialog<T>(owner);
        }

        // Never call ShowDialog against an invisible owner: open as an independent Topmost CenterScreen window.
        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        var tcs = new TaskCompletionSource<T?>();
        dialog.Closed += (_, _) =>
        {
            if (!tcs.Task.IsCompleted)
            {
                tcs.TrySetResult(default);
            }
        };

        if (dialog is IResultWindow<T> resultWindow)
        {
            resultWindow.ResultReady += (_, res) => tcs.TrySetResult(res);
        }

        dialog.Show();
        return await tcs.Task;
    }
}

public interface IResultWindow<T>
{
    event EventHandler<T>? ResultReady;
}
