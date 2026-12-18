using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Microsoft.Windows.Storage.Pickers;
using System.Diagnostics;
using XBsync.Models;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;

namespace XBsync.Services;

public interface IDesktopUiService
{
    Task<AuthenticationResult> WithDeviceCodeDialogAsync(DeviceCodePrompt prompt, Func<CancellationToken, Task<AuthenticationResult>> authenticate, CancellationToken cancellationToken);
    void CopyText(string text);
    Task<string?> ChooseDownloadFolderAsync(CancellationToken cancellationToken);
    Task InvokeAsync(Action action, CancellationToken cancellationToken = default);
    Task<string?> ChooseReplacementFileAsync(CancellationToken cancellationToken);
    Task<string?> ChooseBackupManifestAsync(CancellationToken cancellationToken);
    Task<bool> ConfirmManagementAsync(string preview, CancellationToken cancellationToken);
    Task OpenDownloadFolderAsync();
    Task OpenBackupsFolderAsync();
    Task OpenLogsFolderAsync();
}

public class DesktopUiService : IDesktopUiService
{
    private readonly SemaphoreSlim _modalGate = new(1, 1);
    private readonly CancellationTokenSource _windowClosed = new();
    private Window? _window;
    private FrameworkElement? _root;
    private DispatcherQueue? _dispatcher;

    public string DownloadFolder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "XBsync");

    public void Attach(Window window, FrameworkElement root)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(root);
        if (!window.DispatcherQueue.HasThreadAccess || !root.DispatcherQueue.HasThreadAccess)
            throw new InvalidOperationException("Attach must run on the window UI thread.");
        if (_window is not null)
        {
            if (ReferenceEquals(_window, window) && ReferenceEquals(_root, root)) return;
            throw new InvalidOperationException("The desktop UI service is already attached to a window.");
        }

        _window = window;
        _root = root;
        window.Closed += (_, _) => _windowClosed.Cancel();
        Volatile.Write(ref _dispatcher, window.DispatcherQueue);
    }

    public Task<AuthenticationResult> WithDeviceCodeDialogAsync(DeviceCodePrompt prompt, Func<CancellationToken, Task<AuthenticationResult>> authenticate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(authenticate);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt.UserCode);
        var uri = prompt.VerificationUri;
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !(uri.Host.Equals("microsoft.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.Equals("login.live.com", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("The sign-in link must be a Microsoft HTTPS address.", nameof(prompt));

        return WithModalAsync(token => ShowDeviceCodeDialogAsync(prompt, authenticate, token), cancellationToken);
    }

    public void CopyText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        _windowClosed.Token.ThrowIfCancellationRequested();
        var dispatcher = Volatile.Read(ref _dispatcher) ?? throw new InvalidOperationException("Attach a window before using the desktop UI service.");
        if (!dispatcher.HasThreadAccess)
            throw new InvalidOperationException("CopyText must run on the window UI thread.");
        var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        data.SetText(text);
        Clipboard.SetContent(data);
        Clipboard.Flush();
    }

    public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return OnUiAsync(() => { action(); return Task.FromResult(true); }, cancellationToken);
    }

    public Task<string?> ChooseDownloadFolderAsync(CancellationToken cancellationToken) => WithModalAsync<string?>(async token =>
    {
        var path = await PickPathAsync(true, "*", "Choose download folder", token);
        if (path is not null) DownloadFolder = path;
        return path;
    }, cancellationToken);

    public Task<string?> ChooseReplacementFileAsync(CancellationToken cancellationToken) =>
        WithModalAsync(token => PickPathAsync(false, "*", "Choose replacement save", token), cancellationToken);

    public Task<string?> ChooseBackupManifestAsync(CancellationToken cancellationToken) =>
        WithModalAsync(token => PickPathAsync(false, ".json", "Choose backup.json", token), cancellationToken);

    private async Task<string?> PickPathAsync(bool folder, string extension, string title, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stage = folder ? "picker.folder" : extension == ".json" ? "picker.backup" : "picker.replacement";
        DiagnosticLog.Write(stage + ".open");
        try
        {
            // Desktop pickers use AppWindow.Id, without UWP window initialization.
            string? path;
            if (folder)
            {
                var picker = new FolderPicker(_window!.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
                var operation = picker.PickSingleFolderAsync();
                path = (await AwaitModalOperationAsync(operation, operation.Cancel, token))?.Path;
            }
            else
            {
                var picker = new FileOpenPicker(_window!.AppWindow.Id) { SuggestedStartLocation = PickerLocationId.Downloads };
                picker.FileTypeFilter.Add(extension);
                var operation = picker.PickSingleFileAsync();
                path = (await AwaitModalOperationAsync(operation, operation.Cancel, token))?.Path;
            }
            token.ThrowIfCancellationRequested();
            DiagnosticLog.Write(stage + (path is null ? ".cancel" : ".selected"));
            return path;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x800704C7) && !token.IsCancellationRequested)
        {
            DiagnosticLog.Write(stage + ".cancel");
            return null;
        }
        catch (Exception ex)
        {
            var id = DiagnosticLog.Write(stage + ".failed", ex);
            token.ThrowIfCancellationRequested();
            return await ManualPathAsync(folder, extension, title, id, token);
        }
    }

    private async Task<string?> ManualPathAsync(bool folder, string extension, string title, string diagnosticId, CancellationToken token)
    {
        var input = new TextBox { PlaceholderText = folder ? @"C:\Users\You\Downloads" : @"C:\Users\You\Downloads\Data",
            Text = folder ? DownloadFolder : "", MinWidth = 340 };
        var help = new TextBlock { Text = $"The Windows file browser failed (diagnostic {diagnosticId}). Paste the full local {(folder ? "folder" : "file")} path, or cancel. No transfer starts until you choose a path.", TextWrapping = TextWrapping.Wrap };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(help); panel.Children.Add(input); panel.Children.Add(error);
        var dialog = new ContentDialog { XamlRoot = GetXamlRoot(), Title = title, Content = panel,
            PrimaryButtonText = "Use path", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
        string? chosen = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                var path = input.Text.Trim().Trim('"');
                if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
                    (folder ? !Directory.Exists(path) : !File.Exists(path)) ||
                    (!folder && extension != "*" && !string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException();
                chosen = Path.GetFullPath(path);
            }
            catch { error.Text = $"Enter an existing local {(folder ? "folder" : "file")} path of the requested type."; args.Cancel = true; }
        };
        if (await ShowDialogAsync(dialog, token) != ContentDialogResult.Primary) return null;
        token.ThrowIfCancellationRequested();
        return chosen;
    }

    public Task<bool> ConfirmManagementAsync(string preview, CancellationToken cancellationToken) => WithModalAsync(async token =>
    {
        var closed = new CheckBox { Content = "The game is closed on every device." };
        var enable = new CheckBox { Content = "Enable experimental cloud writes for this operation." };
        var copy = new Button { Content = "Copy preview" };
        copy.Click += (_, _) => CopyText(preview);
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new ScrollViewer { MaxHeight = 400, Content = new TextBlock
            { Text = preview, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } });
        content.Children.Add(copy);
        content.Children.Add(closed);
        content.Children.Add(enable);
        var dialog = new ContentDialog
        {
            XamlRoot = GetXamlRoot(), Title = "Cloud save preview", Content = content,
            MinWidth = 560, MaxWidth = 760,
            PrimaryButtonText = "Apply to Xbox", IsPrimaryButtonEnabled = false,
            CloseButtonText = "Keep preview only", DefaultButton = ContentDialogButton.Close
        };
        void Update() => dialog.IsPrimaryButtonEnabled = closed.IsChecked == true && enable.IsChecked == true;
        closed.Checked += (_, _) => Update();
        closed.Unchecked += (_, _) => Update();
        enable.Checked += (_, _) => Update();
        enable.Unchecked += (_, _) => Update();
        return await ShowDialogAsync(dialog, token) == ContentDialogResult.Primary;
    }, cancellationToken);

    public Task OpenDownloadFolderAsync() => OpenFolderAsync(DownloadFolder);
    public Task OpenBackupsFolderAsync() => OpenFolderAsync(SaveBackupStore.Root);
    public Task OpenLogsFolderAsync() => OpenFolderAsync(DiagnosticLog.DirectoryPath);

    private Task OpenFolderAsync(string path) => OnUiAsync(async () =>
    {
        var token = _windowClosed.Token;
        await Task.Run(() => Directory.CreateDirectory(path), token);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return true;
    }, _windowClosed.Token);

    private async Task<AuthenticationResult> ShowDeviceCodeDialogAsync(DeviceCodePrompt prompt, Func<CancellationToken, Task<AuthenticationResult>> authenticate, CancellationToken token)
    {
        if (prompt.ExpiresAt <= DateTimeOffset.UtcNow)
            return new(AuthenticationStatus.InteractionRequired, null, "The sign-in code expired. Start Sign in again.");
        var copyStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var copyButton = new Button { Content = "Copy code" };
        copyButton.Click += (_, _) =>
        {
            try
            {
                CopyText(prompt.UserCode);
                copyStatus.Text = "Code copied.";
            }
            catch (Exception exception) when (exception is COMException or UnauthorizedAccessException)
            {
                copyStatus.Text = "Windows could not copy the code. Select it and copy it manually.";
            }
        };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = "Open Microsoft sign-in and enter this code. Keep this dialog open while you sign in.", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = prompt.UserCode, IsTextSelectionEnabled = true, FontSize = 28 });
        content.Children.Add(copyButton);
        content.Children.Add(new HyperlinkButton { Content = "Open Microsoft sign-in", NavigateUri = prompt.VerificationUri });
        content.Children.Add(new TextBlock { Text = $"Code expires at {prompt.ExpiresAt.LocalDateTime:t}.", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(copyStatus);
        var dialog = new ContentDialog
        {
            XamlRoot = GetXamlRoot(),
            Title = "Sign in to Xbox",
            Content = content,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.None
        };
        var authenticationCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var dialogCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dismissed = false;
        dialog.Opened += (_, _) => opened.TrySetResult(true);
        dialog.Closing += (_, _) =>
        {
            dismissed = true;
            authenticationCancellation.Cancel();
        };
        Task<ContentDialogResult>? showing = null;
        Task<AuthenticationResult>? authentication = null;
        try
        {
            showing = ShowDialogAsync(dialog, dialogCancellation.Token);
            if (await Task.WhenAny(showing, opened.Task).WaitAsync(token) == showing)
            {
                await showing;
                token.ThrowIfCancellationRequested();
                return new(AuthenticationStatus.InteractionRequired, null, "Sign-in cancelled.");
            }
            token.ThrowIfCancellationRequested();
            if (dismissed) return new(AuthenticationStatus.InteractionRequired, null, "Sign-in cancelled.");
            authentication = Task.Run(() => authenticate(authenticationCancellation.Token), authenticationCancellation.Token);
            var completed = await Task.WhenAny(authentication, showing).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (completed == showing || dismissed)
            {
                await showing;
                token.ThrowIfCancellationRequested();
                return new(AuthenticationStatus.InteractionRequired, null, "Sign-in cancelled.");
            }
            return await authentication.WaitAsync(token);
        }
        catch (OperationCanceledException) when (dismissed && !token.IsCancellationRequested)
        {
            return new(AuthenticationStatus.InteractionRequired, null, "Sign-in cancelled.");
        }
        finally
        {
            authenticationCancellation.Cancel();
            dialogCancellation.Cancel();
            try
            {
                if (showing is not null)
                {
                    try { await showing; }
                    catch (OperationCanceledException) when (dialogCancellation.IsCancellationRequested) { }
                }
            }
            finally
            {
                if (authentication is null) authenticationCancellation.Dispose();
                else _ = authentication.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    authenticationCancellation.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private XamlRoot GetXamlRoot() => _root?.XamlRoot ?? throw new InvalidOperationException("The attached window content must be loaded before showing a dialog.");

    private async Task<T> WithModalAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _windowClosed.Token);
        await _modalGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            var result = await OnUiAsync(() => action(linked.Token), linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        finally { _modalGate.Release(); }
    }

    private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog, CancellationToken token)
    {
        void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
        {
            if (token.IsCancellationRequested) sender.Hide();
        }
        dialog.Opened += OnOpened;
        try
        {
            token.ThrowIfCancellationRequested();
            return await AwaitModalOperationAsync(dialog.ShowAsync(), dialog.Hide, token);
        }
        finally { dialog.Opened -= OnOpened; }
    }

    private async Task<T> AwaitModalOperationAsync<T>(IAsyncOperation<T> operation, Action dismiss, CancellationToken token)
    {
        var pending = operation.AsTask();
        try { return await pending.WaitAsync(token); }
        finally
        {
            if (!pending.IsCompleted)
            {
                try
                {
                    await OnUiAsync(() =>
                    {
                        dismiss();
                        return Task.FromResult(true);
                    }, CancellationToken.None);
                    await pending;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) { DiagnosticLog.Write("modal.cleanup.failed", ex); }
            }
        }
    }

    private async Task<T> OnUiAsync<T>(Func<Task<T>> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dispatcher = Volatile.Read(ref _dispatcher) ?? throw new InvalidOperationException("Attach a window before using the desktop UI service.");
        if (dispatcher.HasThreadAccess) return await action();

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => completion.TrySetCanceled(token));
        if (!dispatcher.TryEnqueue(async () =>
        {
            if (completion.Task.IsCompleted) return;
            registration.Dispose();
            try
            {
                token.ThrowIfCancellationRequested();
                completion.TrySetResult(await action());
            }
            catch (OperationCanceledException exception) { completion.TrySetCanceled(exception.CancellationToken); }
            catch (Exception exception) { completion.TrySetException(exception); }
        }))
            throw new InvalidOperationException("The window UI dispatcher is no longer available.");
        return await completion.Task.ConfigureAwait(false);
    }
}
