// File: Project-LightWatch-App/src/LightWatch.App/Controls/WorldMapControl.xaml.cs
// Purpose: Loads the Natural Earth 1:110m Hard Light SVG world map at 2000x1000 vector clarity
//          and renders multi-ring glowing 3-state datacenter pins with readable city names.

using LightWatch.Core.Models;
using LightWatch.Core.Network;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace LightWatch.App.Controls;

public sealed partial class WorldMapControl : UserControl
{
    private sealed record PinVisual(
        Border GlowRing,
        Border InnerRing,
        Ellipse CoreDot,
        TextBlock CityLabel,
        TextBlock StateLabel);

    private readonly Dictionary<string, PinVisual> _pinVisuals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DatacenterEntry> _dcByCode = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProbeResult> _probeByCode = new(StringComparer.OrdinalIgnoreCase);

    public WorldMapControl()
    {
        InitializeComponent();
        LoadVectorBaseMap();
    }

    private void LoadVectorBaseMap()
    {
        string mapPath = System.IO.Path.Combine(App.Runtime.AppBaseDirectory, "Assets", "Map", "world_map.svg");
        if (File.Exists(mapPath))
        {
            WorldMapSvgImage.Source = new SvgImageSource(new Uri(mapPath))
            {
                RasterizePixelWidth = 2000,
                RasterizePixelHeight = 1000
            };
        }
    }

    public void LoadDatacenters(ServerDatabase db)
    {
        PinCanvas.Children.Clear();
        _pinVisuals.Clear();
        _dcByCode.Clear();

        foreach (DatacenterEntry dc in db.Datacenters)
        {
            _dcByCode[dc.Code] = dc;

            double px = Math.Clamp(dc.MapX, 0.04, 0.96) * 1000.0;
            double py = Math.Clamp(dc.MapY, 0.06, 0.94) * 500.0;

            var glowRing = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var innerRing = new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1.6),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var coreDot = new Ellipse
            {
                Width = 8,
                Height = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            innerRing.Child = coreDot;
            glowRing.Child = innerRing;

            string shortCity = dc.DisplayName.Split('(')[0].Trim();
            var cityLabel = new TextBlock
            {
                Text = shortCity,
                FontSize = 10.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(240, 244, 241, 234)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0)
            };

            var stateLabel = new TextBlock
            {
                Text = "DEFAULT",
                FontSize = 8,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromArgb(180, 159, 176, 199)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, -2, 0, 0)
            };

            var pinStack = new StackPanel
            {
                Width = 76,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
                IsTapEnabled = true,
                IsDoubleTapEnabled = true
            };
            pinStack.Children.Add(glowRing);
            pinStack.Children.Add(cityLabel);
            pinStack.Children.Add(stateLabel);

            string code = dc.Code;
            pinStack.Tapped += (_, _) =>
            {
                App.Runtime.ToggleServerState(code);
                ShowHoverInfo(code);
            };
            pinStack.DoubleTapped += (_, e) =>
            {
                e.Handled = true;
                App.Runtime.ResetServerToDefault(code);
                ShowHoverInfo(code);
            };
            pinStack.PointerEntered += (_, _) =>
            {
                glowRing.Scale = new System.Numerics.Vector3(1.18f, 1.18f, 1f);
                ShowHoverInfo(code);
            };
            pinStack.PointerExited += (_, _) =>
            {
                glowRing.Scale = new System.Numerics.Vector3(1f, 1f, 1f);
                HoverInfoCard.Visibility = Visibility.Collapsed;
            };

            Canvas.SetLeft(pinStack, px - 38);
            Canvas.SetTop(pinStack, py - 15);
            PinCanvas.Children.Add(pinStack);

            _pinVisuals[code] = new PinVisual(glowRing, innerRing, coreDot, cityLabel, stateLabel);
        }

        RefreshStates();
    }

    public void ApplySweepResults(LatencySweepReport report)
    {
        _probeByCode.Clear();
        foreach (ProbeResult r in report.Results)
        {
            _probeByCode[r.Code] = r;
        }
    }

    public void RefreshStates()
    {
        foreach (var kv in _pinVisuals)
        {
            ServerSelectionState state = App.Runtime.GetServerState(kv.Key);
            PinVisual pv = kv.Value;

            switch (state)
            {
                case ServerSelectionState.Preferred:
                    pv.GlowRing.Background = new SolidColorBrush(Color.FromArgb(52, 34, 197, 94));
                    pv.GlowRing.BorderBrush = new SolidColorBrush(Color.FromArgb(140, 74, 222, 128));
                    pv.InnerRing.Background = new SolidColorBrush(Color.FromArgb(90, 34, 197, 94));
                    pv.InnerRing.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 74, 222, 128));
                    pv.CoreDot.Fill = new SolidColorBrush(Color.FromArgb(255, 134, 239, 172));
                    pv.CityLabel.Foreground = new SolidColorBrush(Color.FromArgb(255, 220, 252, 231));
                    pv.StateLabel.Text = "PREFERRED";
                    pv.StateLabel.Foreground = new SolidColorBrush(Color.FromArgb(240, 74, 222, 128));
                    break;

                case ServerSelectionState.Blocked:
                    pv.GlowRing.Background = new SolidColorBrush(Color.FromArgb(52, 239, 68, 68));
                    pv.GlowRing.BorderBrush = new SolidColorBrush(Color.FromArgb(140, 248, 113, 113));
                    pv.InnerRing.Background = new SolidColorBrush(Color.FromArgb(90, 239, 68, 68));
                    pv.InnerRing.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 248, 113, 113));
                    pv.CoreDot.Fill = new SolidColorBrush(Color.FromArgb(255, 252, 165, 165));
                    pv.CityLabel.Foreground = new SolidColorBrush(Color.FromArgb(255, 254, 226, 226));
                    pv.StateLabel.Text = "BLOCKED";
                    pv.StateLabel.Foreground = new SolidColorBrush(Color.FromArgb(240, 248, 113, 113));
                    break;

                default:
                    pv.GlowRing.Background = new SolidColorBrush(Color.FromArgb(24, 40, 200, 255));
                    pv.GlowRing.BorderBrush = new SolidColorBrush(Color.FromArgb(55, 159, 176, 199));
                    pv.InnerRing.Background = new SolidColorBrush(Color.FromArgb(130, 11, 19, 32));
                    pv.InnerRing.BorderBrush = new SolidColorBrush(Color.FromArgb(225, 226, 236, 246));
                    pv.CoreDot.Fill = new SolidColorBrush(Color.FromArgb(230, 40, 200, 255));
                    pv.CityLabel.Foreground = new SolidColorBrush(Color.FromArgb(235, 244, 241, 234));
                    pv.StateLabel.Text = "DEFAULT";
                    pv.StateLabel.Foreground = new SolidColorBrush(Color.FromArgb(175, 159, 176, 199));
                    break;
            }
        }
    }

    private void ShowHoverInfo(string code)
    {
        if (!_dcByCode.TryGetValue(code, out DatacenterEntry? dc)) return;

        ServerSelectionState state = App.Runtime.GetServerState(code);
        string stateText = state switch
        {
            ServerSelectionState.Preferred => "PREFERRED",
            ServerSelectionState.Blocked => "BLOCKED",
            _ => "DEFAULT"
        };

        HoverTitleText.Text = $"{dc.DisplayName.Split('(')[0].Trim()} ({dc.Code.ToUpperInvariant()})";

        if (_probeByCode.TryGetValue(code, out ProbeResult? p))
        {
            HoverMetricsText.Text = p.Reachable
                ? $"{p.AvgMs:0} ms  •  ±{p.JitterMs:0} ms stability  •  {stateText}"
                : $"Offline / Timeout  •  {stateText}";
        }
        else
        {
            HoverMetricsText.Text = $"Not tested yet  •  {stateText}";
        }

        string flagPath = System.IO.Path.Combine(App.Runtime.FlagsDirectory, $"{dc.CountryCode}.svg");
        if (!string.IsNullOrWhiteSpace(dc.CountryCode) && File.Exists(flagPath))
        {
            HoverFlagImage.Source = new SvgImageSource(new Uri(flagPath));
            HoverFlagImage.Visibility = Visibility.Visible;
        }
        else
        {
            HoverFlagImage.Visibility = Visibility.Collapsed;
        }

        HoverInfoCard.Visibility = Visibility.Visible;
    }
}