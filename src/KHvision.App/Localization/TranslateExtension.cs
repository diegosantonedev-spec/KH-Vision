using Avalonia.Data;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using KHvision.Core.Localization;

namespace KHvision.App.Localization;

/// <summary>
/// MarkupExtension XAML reattiva (<c>{loc:T Key}</c>) che restituisce un binding di riflessione
/// sull'indexer di <see cref="LocalizationService.Instance"/> per il cambio lingua istantaneo in live.
/// </summary>
public sealed class TExtension : MarkupExtension
{
    public TExtension()
    {
    }

    public TExtension(string key)
    {
        Key = key;
    }

    public string Key { get; set; } = string.Empty;

    public string? StringFormat { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new ReflectionBindingExtension($"[{Key}]")
        {
            Source = LocalizationService.Instance,
            Mode = BindingMode.OneWay
        };

        if (!string.IsNullOrEmpty(StringFormat))
        {
            binding.StringFormat = StringFormat;
        }

        return binding.ProvideValue(serviceProvider);
    }
}
