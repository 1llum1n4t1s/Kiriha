using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Kagayoi.Support.Client;
using Kiriha.Services;

namespace Kiriha.Views;

/// <summary>メール認証を挟んでKagayoi Supportへ問い合わせを登録するダイアログ。</summary>
internal sealed class SupportDialog : ThemedDialogWindow
{
    internal const double CompactMinHeight = 420;
    internal const double CompactHeight = 460;
    internal const double VerificationMinHeight = 520;
    internal const double VerificationHeight = 540;

    private static readonly SupportApiClient Client = new(
        new SupportClientOptions
        {
            ProductId = "kiriha",
            Channel = "desktop",
            ErrorSink = (operation, exception) =>
                Logger.Log($"サポートAPI ({operation}) に失敗: {exception.Message}", LogLevel.Debug),
        });
    private readonly CancellationTokenSource _cancellation = new();
    private readonly SupportSubmissionSession _session = new(Client);
    private bool _isCodeRequested;
    private readonly TextBox _nameBox = new() { MaxLength = 100 };
    private readonly TextBox _emailBox = new() { MaxLength = 254 };
    private readonly ComboBox _categoryBox = new();
    private readonly TextBox _contentBox = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        MinHeight = 72,
        MaxLength = 10_000,
    };
    private readonly TextBox _codeBox = new() { MaxLength = 6, Width = 160 };
    private readonly StackPanel _codePanel = new()
    {
        IsVisible = false,
        Orientation = Orientation.Vertical,
        VerticalAlignment = VerticalAlignment.Center,
        Spacing = 6,
    };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _sendButton = CreateButton("Text.Support.Send");
    private readonly Button _resendButton = CreateButton("Text.License.ResendCode");
    private readonly Button _changeEmailButton = CreateButton("Text.Support.ChangeEmail");
    private readonly Button _cancelButton = CreateButton("Text.Common.Cancel");

    internal SupportDialog(bool useAcrylic) : base(useAcrylic)
    {
        Title = LocalizationService.Text("Text.Support.Title");
        Width = 560;
        Height = CompactHeight;
        MinWidth = 520;
        MinHeight = CompactMinHeight;
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = true;

        _categoryBox.Items.Add(Category("bug", "Text.Support.Category.Bug"));
        _categoryBox.Items.Add(Category("question", "Text.Support.Category.Question"));
        _categoryBox.Items.Add(Category("feature", "Text.Support.Category.Feature"));
        _categoryBox.Items.Add(Category("billing", "Text.Support.Category.Billing"));
        _categoryBox.Items.Add(Category("other", "Text.Support.Category.Other"));
        _categoryBox.SelectedIndex = 1;

        AutomationProperties.SetName(_nameBox, LocalizationService.Text("Text.Support.Name"));
        AutomationProperties.SetName(_emailBox, LocalizationService.Text("Text.Support.Email"));
        AutomationProperties.SetName(_categoryBox, LocalizationService.Text("Text.Support.Category"));
        AutomationProperties.SetName(_contentBox, LocalizationService.Text("Text.Support.Message"));
        AutomationProperties.SetName(_codeBox, LocalizationService.Text("Text.License.CodePlaceholder"));

        var codeActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 10,
            Children = { _codeBox, _resendButton, _changeEmailButton },
        };
        _codePanel.Children.Add(Label("Text.License.CodePlaceholder"));
        _codePanel.Children.Add(codeActions);
        _sendButton.Click += SendButton_Click;
        _resendButton.Click += ResendButton_Click;
        _changeEmailButton.Click += ChangeEmailButton_Click;
        _sendButton.IsDefault = true;
        _cancelButton.IsCancel = true;
        _cancelButton.Click += (_, _) => Close();
        Closed += (_, _) => _cancellation.Cancel();

        var statusButton = CreateButton("Text.Support.Status");
        statusButton.Click += StatusButton_Click;
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(22, 0, 22, 18),
            Spacing = 10,
            Children = { statusButton, _cancelButton, _sendButton },
        };
        _message.Margin = new Thickness(22, 0, 22, 8);
        var nameAndEmail = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,12,*"),
        };
        var nameField = Field("Text.Support.Name", _nameBox);
        var emailField = Field("Text.Support.Email", _emailBox);
        Grid.SetColumn(emailField, 2);
        nameAndEmail.Children.Add(nameField);
        nameAndEmail.Children.Add(emailField);

        var title = new TextBlock
        {
            Text = LocalizationService.Text("Text.Support.Title"),
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
        };
        var subtitle = new TextBlock
        {
            Text = LocalizationService.Text("Text.Support.Subtitle"),
            TextWrapping = TextWrapping.Wrap,
        };
        var categoryField = Field("Text.Support.Category", _categoryBox);
        var messageLabel = Label("Text.Support.Message");
        var form = new Grid
        {
            Margin = new Thickness(22, 16, 22, 8),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*,Auto"),
            RowSpacing = 7,
        };
        AddRow(form, title, 0);
        AddRow(form, subtitle, 1);
        AddRow(form, nameAndEmail, 2);
        AddRow(form, categoryField, 3);
        AddRow(form, messageLabel, 4);
        AddRow(form, _contentBox, 5);
        AddRow(form, _codePanel, 6);

        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto") };
        Grid.SetRow(_message, 1);
        Grid.SetRow(actions, 2);
        layout.Children.Add(form);
        layout.Children.Add(_message);
        layout.Children.Add(actions);
        DialogContent = layout;
        Opened += (_, _) => _nameBox.Focus();
    }

    private static ComboBoxItem Category(string value, string textKey)
        => new() { Tag = value, Content = LocalizationService.Text(textKey) };

    private static Button CreateButton(string textKey)
    {
        var button = new Button
        {
            Content = LocalizationService.Text(textKey),
            MinWidth = 110,
            Padding = new Thickness(16, 8),
            CornerRadius = new CornerRadius(10),
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        button.Classes.Add("cmd");
        return button;
    }

    private static TextBlock Label(string textKey)
        => new()
        {
            Text = LocalizationService.Text(textKey),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
        };

    private static StackPanel Field(string textKey, Control input)
        => new()
        {
            Spacing = 6,
            Children = { Label(textKey), input },
        };

    private static void AddRow(Grid grid, Control control, int row)
    {
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    private async void SendButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_categoryBox.SelectedItem is not ComboBoxItem { Tag: string category })
        {
            SetMessage("Text.Support.InvalidFields");
            return;
        }

        var ticketInput = CreateTicketInput(category);
        var validation = SupportInputRules.Validate(_emailBox.Text, ticketInput);
        if (validation != SupportInputValidation.Valid)
        {
            SetMessage(validation == SupportInputValidation.InvalidEmail
                ? "Text.Support.InvalidEmail"
                : "Text.Support.InvalidFields");
            return;
        }

        try
        {
            SetBusy(true);
            if (!_isCodeRequested)
            {
                await RequestCodeAsync();
                return;
            }

            var code = _codeBox.Text?.Trim() ?? string.Empty;
            if (code.Length != 6 || !code.All(char.IsAsciiDigit))
            {
                SetMessage("Text.License.Msg.EnterCode");
                return;
            }

            SetMessage("Text.License.Msg.Verifying");
            var submitted = await _session.VerifyAndSubmitAsync(
                code,
                CreateTicketInput(category),
                _cancellation.Token);
            if (submitted.Status == SupportSubmissionStatus.Submitted
                && submitted.Reference is { Length: > 0 } reference)
            {
                SetMessage("Text.Support.Success", reference);
                _nameBox.IsEnabled = false;
                _categoryBox.IsEnabled = false;
                _contentBox.IsEnabled = false;
                _codeBox.IsEnabled = false;
                SetVerificationPanelVisible(false);
                _sendButton.IsVisible = false;
                _cancelButton.Content = LocalizationService.Text("Text.Common.Close");
                return;
            }

            if (submitted.Status == SupportSubmissionStatus.InvalidCode)
            {
                SetMessage("Text.License.Msg.InvalidCode");
                return;
            }

            SetMessage(submitted.Status == SupportSubmissionStatus.InvalidRequest
                ? "Text.Support.InvalidFields"
                : "Text.License.Msg.ServerUnreachable");
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            // ダイアログを閉じたため、完了後のUI更新は行わない。
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void ResendButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!SupportInputRules.IsValidEmail(_emailBox.Text))
        {
            SetMessage("Text.Support.InvalidEmail");
            return;
        }

        try
        {
            SetBusy(true);
            await RequestCodeAsync();
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            // ダイアログを閉じたため、完了後のUI更新は行わない。
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void ChangeEmailButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _isCodeRequested = false;
        _emailBox.IsEnabled = true;
        _codeBox.Text = string.Empty;
        SetVerificationPanelVisible(false);
        _sendButton.Content = LocalizationService.Text("Text.Support.Send");
        _message.Text = string.Empty;
        _emailBox.Focus();
    }

    private async Task RequestCodeAsync()
    {
        SetMessage("Text.License.Msg.Sending");
        var requested = await _session.RequestCodeAsync(
            _emailBox.Text!, _cancellation.Token);
        switch (requested)
        {
            case SupportRequestCodeStatus.Sent:
                _isCodeRequested = true;
                _emailBox.IsEnabled = false;
                _codeBox.Text = string.Empty;
                SetVerificationPanelVisible(true);
                _sendButton.Content = LocalizationService.Text("Text.Support.VerifyAndSend");
                SetMessage("Text.License.Msg.CodeSent");
                _codeBox.Focus();
                break;
            case SupportRequestCodeStatus.InvalidEmail:
                SetMessage("Text.Support.InvalidEmail");
                break;
            case SupportRequestCodeStatus.TooSoon:
                SetMessage("Text.Support.TooSoon");
                break;
            default:
                SetMessage("Text.License.Msg.ServerUnreachable");
                break;
        }
    }

    private void StatusButton_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Client.PortalUri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            Logger.LogException("お問い合わせ状況確認ページを開けませんでした", ex);
            SetMessage("Text.License.Msg.ServerUnreachable");
        }
    }

    private void SetBusy(bool busy)
    {
        _sendButton.IsEnabled = !busy;
        _resendButton.IsEnabled = !busy;
        _changeEmailButton.IsEnabled = !busy;
        _cancelButton.IsEnabled = !busy;
        _emailBox.IsEnabled = !busy && !_isCodeRequested;
        _codeBox.IsEnabled = !busy;
    }

    private void SetVerificationPanelVisible(bool visible)
    {
        _codePanel.IsVisible = visible;
        MinHeight = visible ? VerificationMinHeight : CompactMinHeight;
        if (visible && Height < VerificationHeight)
            Height = VerificationHeight;
        else if (!visible && Math.Abs(Height - VerificationHeight) < 0.5)
            Height = CompactHeight;
    }

    private void SetMessage(string textKey, params object?[] args)
        => _message.Text = args.Length == 0
            ? LocalizationService.Text(textKey)
            : LocalizationService.Text(textKey, args);

    private SupportTicketInput CreateTicketInput(string category)
        => new()
        {
            Name = _nameBox.Text,
            Category = category,
            Content = _contentBox.Text ?? string.Empty,
            AppVersion = typeof(SupportDialog).Assembly.GetName().Version?.ToString(3),
            OsVersion = Environment.OSVersion.VersionString,
            Locale = LocalizationService.CurrentLocale,
        };
}
