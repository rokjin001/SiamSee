using System.Windows;
using System.Windows.Media;

namespace SiamCore;

public static class ThemeManager
{
    public static bool IsDark { get; private set; }

    public static void ApplyTheme(ResourceDictionary resources, bool dark)
    {
        IsDark = dark;
        if (dark)
        {
            SetBrush(resources, "BgPrimaryBrush", "#1F1916");
            SetBrush(resources, "BgSecondaryBrush", "#2B221E");
            SetBrush(resources, "BgCardBrush", "#332924");
            SetBrush(resources, "BgCanvasBrush", "#161210");
            SetBrush(resources, "BorderSubtleBrush", "#4A3B33");
            SetBrush(resources, "TextPrimaryBrush", "#FAF2E9");
            SetBrush(resources, "TextSecondaryBrush", "#BCA89B");
            SetBrush(resources, "AccentChocoBrush", "#C78D6B");
            SetBrush(resources, "AccentChocoHoverBrush", "#D8A181");
            SetBrush(resources, "AccentBlushBrush", "#F29BB2");
            SetBrush(resources, "AccentMintBrush", "#6EB5A3");
        }
        else
        {
            SetBrush(resources, "BgPrimaryBrush", "#FFFBF5");
            SetBrush(resources, "BgSecondaryBrush", "#FFF4E6");
            SetBrush(resources, "BgCardBrush", "#FFFFFF");
            SetBrush(resources, "BgCanvasBrush", "#F5ECE1");
            SetBrush(resources, "BorderSubtleBrush", "#E8D9C5");
            SetBrush(resources, "TextPrimaryBrush", "#3B2A20");
            SetBrush(resources, "TextSecondaryBrush", "#7A6252");
            SetBrush(resources, "AccentChocoBrush", "#5C3D2E");
            SetBrush(resources, "AccentChocoHoverBrush", "#462D21");
            SetBrush(resources, "AccentBlushBrush", "#F29BB2");
            SetBrush(resources, "AccentMintBrush", "#6EB5A3");
        }
    }

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        res[key] = brush;
    }
}
