using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using SentinelDriver.Core.Models;

namespace SentinelDriver.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Visible;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not Visibility.Visible;
}

public sealed class NullOrEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => !string.IsNullOrWhiteSpace(value?.ToString()) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class PositiveIntToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int i && i > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

public sealed class IntEqualsToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int current && parameter != null && int.TryParse(parameter.ToString(), out int target))
            return current == target ? Visibility.Visible : Visibility.Collapsed;
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class StepCompletedBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int current && parameter != null && int.TryParse(parameter.ToString(), out int stepNum))
        {
            if (current == stepNum)
                return Application.Current?.TryFindResource("AccentFillColorDefaultBrush") ?? new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4));
            if (current > stepNum)
                return Application.Current?.TryFindResource("SystemFillColorSuccessBrush") ?? new SolidColorBrush(Color.FromRgb(0x6C, 0xCB, 0x5F));
        }
        return Application.Current?.TryFindResource("ControlStrokeColorDefaultBrush") ?? new SolidColorBrush(Color.FromArgb(0x28, 0x80, 0x80, 0x80));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class StatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is DriverComparisonStatus status)
        {
            return status switch
            {
                DriverComparisonStatus.UpdateAvailable => new SolidColorBrush(Color.FromRgb(0x6C, 0xCB, 0x5F)), // Windows 11 Success muted green
                DriverComparisonStatus.UpToDate => new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0x9E)),        // Neutral subtle gray
                DriverComparisonStatus.InstalledNewer => new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)),  // Windows 11 Info muted blue
                DriverComparisonStatus.AltBranch => new SolidColorBrush(Color.FromRgb(0xFC, 0xE1, 0x00)),       // Windows 11 Caution amber
                DriverComparisonStatus.Incompatible => new SolidColorBrush(Color.FromRgb(0xFF, 0x99, 0xA4)),    // Windows 11 Critical soft red
                _ => new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A))
            };
        }

        return new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class RiskToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is MsiRiskLevel risk)
        {
            return risk switch
            {
                MsiRiskLevel.SafeRecommended => new SolidColorBrush(Color.FromRgb(0x6C, 0xCB, 0x5F)),
                MsiRiskLevel.Caution => new SolidColorBrush(Color.FromRgb(0xFC, 0xE1, 0x00)),
                MsiRiskLevel.HighRiskLocked => new SolidColorBrush(Color.FromRgb(0xFF, 0x99, 0xA4)),
                _ => new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A))
            };
        }
        return new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class ConsoleLevelToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is ConsoleLogLevel lvl)
        {
            return lvl switch
            {
                ConsoleLogLevel.Download => new SolidColorBrush(Color.FromRgb(0x3B, 0x9E, 0xFF)), // Windows Terminal calm blue
                ConsoleLogLevel.Verify => new SolidColorBrush(Color.FromRgb(0x2E, 0xA8, 0x9C)),   // Subtle teal
                ConsoleLogLevel.Backup => new SolidColorBrush(Color.FromRgb(0xC2, 0x98, 0x38)),   // Muted amber
                ConsoleLogLevel.Install => new SolidColorBrush(Color.FromRgb(0x9A, 0x7E, 0xD6)),  // Subtle violet
                ConsoleLogLevel.Success => new SolidColorBrush(Color.FromRgb(0x57, 0xB8, 0x5A)),  // Fluent success green
                ConsoleLogLevel.Warning => new SolidColorBrush(Color.FromRgb(0xD8, 0xA0, 0x22)),  // Fluent caution amber
                ConsoleLogLevel.Error => new SolidColorBrush(Color.FromRgb(0xE0, 0x5B, 0x67)),    // Fluent critical red
                _ => new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A))
            };
        }
        return new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class JobStageToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is OperationJobStage stage)
        {
            return stage switch
            {
                OperationJobStage.Downloading or OperationJobStage.Verifying or OperationJobStage.Extracting => new SolidColorBrush(Color.FromRgb(0x3B, 0x9E, 0xFF)),
                OperationJobStage.BackingUp => new SolidColorBrush(Color.FromRgb(0xC2, 0x98, 0x38)),
                OperationJobStage.Installing => new SolidColorBrush(Color.FromRgb(0x9A, 0x7E, 0xD6)),
                OperationJobStage.Completed => new SolidColorBrush(Color.FromRgb(0x57, 0xB8, 0x5A)),
                OperationJobStage.RebootRequired => new SolidColorBrush(Color.FromRgb(0xD8, 0xA0, 0x22)),
                OperationJobStage.Failed => new SolidColorBrush(Color.FromRgb(0xE0, 0x5B, 0x67)),
                _ => new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A))
            };
        }
        return new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class RestoreDiffToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is DriverRestoreComparisonStatus st)
        {
            return st switch
            {
                DriverRestoreComparisonStatus.SameVersion => new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A)),
                DriverRestoreComparisonStatus.DifferentVersionRestorable => new SolidColorBrush(Color.FromRgb(0x57, 0xB8, 0x5A)),
                _ => new SolidColorBrush(Color.FromRgb(0xD8, 0xA0, 0x22))
            };
        }
        return new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
