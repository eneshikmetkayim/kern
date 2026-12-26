using System.Windows.Data;
using System.Windows.Markup;
using SentinelDriver.Core.Services;

namespace SentinelDriver.App.Converters;

/// <summary>
/// Reactive XAML localization markup extension: {loc:Loc Nav.Home}
/// Automatically updates all bound UI elements instantaneously on runtime language switch.
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public string Key { get; set; }

    public LocExtension(string key)
    {
        Key = key;
    }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding($"[{Key}]")
        {
            Source = LocalizationService.Instance,
            Mode = BindingMode.OneWay
        };
        return binding.ProvideValue(serviceProvider);
    }
}
