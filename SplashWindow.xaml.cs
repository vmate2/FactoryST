using System;
using System.Windows;
using System.Windows.Media.Imaging;

namespace FactoryST;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
        TryLoadLogo();
    }

    private void TryLoadLogo()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/logo.png", UriKind.Absolute);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = uri;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            LogoImage.Source = bmp;
            FallbackLogoPanel.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // Keep built-in vector fallback emblem visible if logo.png is missing
            FallbackLogoPanel.Visibility = Visibility.Visible;
        }
    }

    public void UpdateProgress(double percent, string statusMessage)
    {
        double clamped = Math.Clamp(percent, 0, 100);
        LoadProgressBar.Value = clamped;
        PercentText.Text = $"{(int)Math.Round(clamped)}%";
        StatusText.Text = statusMessage;
    }
}