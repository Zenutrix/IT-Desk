using Avalonia.Controls;
using Avalonia.Styling;

namespace ITDesk.App.Views;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
        UpdateLogo();
        ActualThemeVariantChanged += (_, _) => UpdateLogo();
    }

    /// <summary>Auf dunklem Grund die helle Logo-Variante (Vorgabe aus dem Logo-Paket).</summary>
    private void UpdateLogo()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        LogoLight.IsVisible = !dark;
        LogoDark.IsVisible = dark;
    }
}
