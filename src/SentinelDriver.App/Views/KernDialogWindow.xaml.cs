using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using SentinelDriver.Core;
using SentinelDriver.Core.Services;
using Wpf.Ui.Controls;

namespace SentinelDriver.App.Views;

public enum KernDialogKind
{
    Elevation,
    Confirm,
    Warning,
    Info,
    Error
}

public partial class KernDialogWindow : FluentWindow
{
    public bool PrimaryConfirmed { get; private set; }

    public KernDialogWindow(
        KernDialogKind kind,
        string title,
        string message,
        string primaryButtonText,
        string? secondaryButtonText,
        string? bulletHeader = null,
        IReadOnlyList<string>? bullets = null,
        FlowDirection flowDirection = FlowDirection.LeftToRight)
    {
        InitializeComponent();

        var loc = LocalizationService.Instance;
        FlowDirection = flowDirection;
        Title = title;
        AutomationProperties.SetName(this, title);

        TxtTitle.Text = title;
        TxtMessage.Text = message;
        BtnPrimary.Content = primaryButtonText;
        AutomationProperties.SetName(BtnPrimary, primaryButtonText);

        string closeLabel = loc["Dialog.CloseTooltip"];
        BtnCloseX.ToolTip = closeLabel;
        AutomationProperties.SetName(BtnCloseX, closeLabel);

        if (string.IsNullOrWhiteSpace(secondaryButtonText))
        {
            BtnSecondary.Visibility = Visibility.Collapsed;
            BtnSecondary.IsCancel = false;
        }
        else
        {
            BtnSecondary.Content = secondaryButtonText;
            AutomationProperties.SetName(BtnSecondary, secondaryButtonText);
            BtnSecondary.IsCancel = true;
        }

        if (bullets != null && bullets.Count > 0)
        {
            BulletContainer.Visibility = Visibility.Visible;
            TxtBulletHeader.Text = string.IsNullOrWhiteSpace(bulletHeader)
                ? loc["Dialog.ScopeHeader"]
                : bulletHeader;
            BulletList.ItemsSource = bullets;
        }

        ApplyKindVisuals(kind);
        Loaded += (_, _) => BtnPrimary.Focus();
    }

    private void ApplyKindVisuals(KernDialogKind kind)
    {
        switch (kind)
        {
            case KernDialogKind.Elevation:
                TxtEyebrow.Text = $"{AppBrand.DisplayName} · UAC";
                DialogIcon.Symbol = SymbolRegular.ShieldKeyhole20;
                BtnPrimary.Icon = new SymbolIcon(SymbolRegular.ShieldKeyhole16);
                DialogIcon.SetResourceReference(ForegroundProperty, "AccentTextFillColorPrimaryBrush");
                break;
            case KernDialogKind.Warning:
                TxtEyebrow.Text = AppBrand.DisplayName;
                DialogIcon.Symbol = SymbolRegular.Warning20;
                DialogIcon.SetResourceReference(ForegroundProperty, "KernSemanticCautionBrush");
                break;
            case KernDialogKind.Error:
                TxtEyebrow.Text = AppBrand.DisplayName;
                DialogIcon.Symbol = SymbolRegular.ErrorCircle20;
                DialogIcon.SetResourceReference(ForegroundProperty, "KernSemanticCriticalBrush");
                break;
            case KernDialogKind.Info:
                TxtEyebrow.Text = AppBrand.DisplayName;
                DialogIcon.Symbol = SymbolRegular.Info20;
                DialogIcon.SetResourceReference(ForegroundProperty, "AccentTextFillColorPrimaryBrush");
                break;
            default:
                TxtEyebrow.Text = AppBrand.DisplayName;
                DialogIcon.Symbol = SymbolRegular.QuestionCircle20;
                DialogIcon.SetResourceReference(ForegroundProperty, "AccentTextFillColorPrimaryBrush");
                break;
        }
    }

    private void PrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        PrimaryConfirmed = true;
        CloseWithResult(true);
    }

    private void SecondaryButton_Click(object sender, RoutedEventArgs e)
    {
        PrimaryConfirmed = false;
        CloseWithResult(false);
    }

    private void CloseWithResult(bool dialogResult)
    {
        try
        {
            DialogResult = dialogResult;
        }
        catch (InvalidOperationException)
        {
            // Safe fallback if shown non-modally (e.g. automated UI verification)
            Close();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SecondaryButton_Click(sender, e);
            e.Handled = true;
        }
    }
}
