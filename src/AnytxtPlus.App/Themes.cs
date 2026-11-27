using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Markup;
using AnytxtPlus.Core;

namespace AnytxtPlus.App;

internal sealed record Theme(string Name, string Category, Color Background, Color Secondary, Color Surface, Color Accent, Color Text, Color AccentText, Color? Middle = null);

internal static class Themes
{
    private static Color ColorOf(string color) => (Color)ColorConverter.ConvertFromString(color);
    private static Theme Make(string name, string category, string background, string secondary, string accent, bool dark = false, string? middle = null)
    {
        return Compose(name, category, ColorOf(background), ColorOf(secondary), ColorOf(accent), dark, middle == null ? null : ColorOf(middle));
    }
    internal static readonly Theme[] All =
    [
        Make("极简白", "精品尝鲜", "#F5F6FA", "#FFFFFF", "#526174"),
        Make("经典蓝", "精品尝鲜", "#E5F1FF", "#BBDFFF", "#246EBE"),
        Make("地海蔚蓝", "精品尝鲜", "#DEF0FF", "#DDE0FF", "#2678BA"),
        Make("樱语红粉", "精品尝鲜", "#FFF0F5", "#F6D3E5", "#A94670"),
        Make("触手生春", "精品尝鲜", "#EFF8DC", "#F8E7D5", "#547329"),
        Make("典雅金", "水墨国风", "#F5EDD9", "#E8D3AC", "#876328"),
        Make("丁香紫", "水墨国风", "#F1EAF5", "#D9C4E2", "#78538E"),
        Make("芸豆青", "水墨国风", "#EAF0E6", "#CFD9C9", "#526B50"),
        Make("辰砂色", "水墨国风", "#F9EAE5", "#E8BCB4", "#A0433D"),
        Make("心想事橙", "神桃美学", "#FFE6A2", "#FFD5EE", "#A65A17", middle: "#FFD0B7"),
        Make("不再焦绿", "神桃美学", "#D7F6A5", "#F7E6F3", "#4B751D", middle: "#E4F5D7"),
        Make("蓝以为情", "神桃美学", "#A7E4FF", "#F4D3FC", "#3766A6", middle: "#DFEEFF"),
        Make("紫属于你", "神桃美学", "#F5C4EA", "#ADF0F1", "#8550AB", middle: "#EBD6F9"),
        Make("香芋啵啵", "缤纷时刻", "#BDA9FF", "#FFD1BB", "#8752B5", middle: "#F2A7F4"),
        Make("海盐粉荔", "缤纷时刻", "#A8C8FF", "#FFAFCB", "#5758A6", middle: "#D5B1E9"),
        Make("橘子汽水", "缤纷时刻", "#FFD1AF", "#EBC1ED", "#A95E3B", middle: "#FFB18F"),
        Make("绿豆冰沙", "缤纷时刻", "#8EDBB8", "#A9DBF4", "#266E66", middle: "#ACDFD0"),
        Make("霓虹灯光", "幻彩机核", "#D86AEF", "#A39AFF", "#7134AD", middle: "#EE78D9"),
        Make("粉墨都市", "幻彩机核", "#B46ACD", "#D7A0A6", "#813A64", middle: "#E5A06A"),
        Make("废土朋克", "幻彩机核", "#83B899", "#B8A568", "#496944", middle: "#D8B36C"),
        Make("魔幻丛林", "幻彩机核", "#46C2A8", "#75B7D6", "#155F60", middle: "#5BC9DC"),
        Make("星河夜色", "深夜工作室", "#101623", "#202B47", "#87A7FF", true),
        Make("极光青", "深夜工作室", "#111E2B", "#203F48", "#75E0D1", true),
        Make("落日余晖", "深夜工作室", "#251C30", "#503648", "#F6AC89", true)
    ];
    internal static Theme Find(string name, string custom, System.Collections.Generic.Dictionary<string, CustomPalette>? palettes = null)
    {
        if (name == "自选颜色" || name.StartsWith("自选颜色 · ", StringComparison.Ordinal))
        {
            try
            {
                var category = name == "自选颜色" ? "水墨国风" : name[7..];
                if (!Categories.Contains(category))
                {
                    return All[0];
                }
                var palette = palettes != null && palettes.TryGetValue(category, out var saved) ? saved : DefaultPalette(category, custom);
                return CustomTheme(category, palette) with
                {
                    Name = name
                };
            }
            catch
            {
                return All[0];
            }
        }
        return All.FirstOrDefault(t => t.Name == name) ?? All[^2];
    }
    internal static string[] Categories => All.Select(t => t.Category).Distinct().ToArray();
    internal static Theme Current(Settings settings) => Find(string.IsNullOrEmpty(settings.Theme) ? settings.Dark ? "星河夜色" : "极简白" : settings.Theme, settings.CustomColor, settings.CustomPalettes);
    internal static string CustomName(string category) => "自选颜色 · " + category;
    internal static CustomPalette DefaultPalette(string category, string? legacy = null)
    {
        var example = All.First(t => t.Category == category);
        return new CustomPalette { ColorCount = category == "水墨国风" || legacy != null ? 1 : category is "神桃美学" or "精品尝鲜" ? 2 : 3, Colors = [legacy ?? PaletteColors.Hex(example.Background), PaletteColors.Hex(example.Middle ?? example.Secondary), PaletteColors.Hex(example.Secondary)] };
    }
    internal static Theme CustomTheme(string category, CustomPalette palette)
    {
        if (palette.ColorCount < 1 || palette.ColorCount > 3 || palette.Colors.Count < palette.ColorCount)
        {
            throw new ArgumentException("自选配色的颜色数量无效。");
        }
        var colors = palette.Colors.Take(palette.ColorCount).Select(c => PaletteColors.TryHex(c, out var parsed) ? parsed : throw new ArgumentException("颜色值无效。")).ToArray();
        var primary = colors[0];
        var dark = category == "深夜工作室" || colors.Average(PaletteColors.Luminance) < .1;
        Color first;
        Color last;
        Color? middle = null;
        if (palette.ColorCount == 1)
        {
            var hsv = PaletteColors.ToHsv(primary);
            var related = PaletteColors.FromHsv(hsv.Hue + (category == "水墨国风" ? 8 : category == "幻彩机核" ? 70 : 35), hsv.Saturation, hsv.Value);
            var baseColor = dark ? ColorOf("#0D1523") : Colors.White;
            var softness = dark ? .72 : category == "水墨国风" ? .68 : category == "幻彩机核" ? .15 : .48;
            first = PaletteColors.Mix(primary, baseColor, softness);
            last = PaletteColors.Mix(related, baseColor, Math.Min(.88, softness + .13));
        }
        else
        {
            first = colors[0];
            last = colors[^1];
            middle = colors.Length == 3 ? colors[1] : null;
        }
        return Compose(CustomName(category), category, first, last, primary, dark, middle);
    }
    private static Theme Compose(string name, string category, Color first, Color last, Color accent, bool dark, Color? middle)
    {
        var text = ColorOf(dark ? "#F2F5FF" : "#202837");
        var neutral = dark ? Colors.Black : Colors.White;
        // 极端明暗混合时，协调背景明度，使渐变途中的文字也保持可读。
        for (var iteration = 0; iteration < 60; iteration++)
        {
            var readable = Enumerable.Range(0, 33).All(i => PaletteColors.Contrast(text, Sample(first, middle, last, i / 32.0)) >= 4.5);
            if (readable)
            {
                break;
            }
            first = PaletteColors.Mix(first, neutral, .05);
            last = PaletteColors.Mix(last, neutral, .05);
            middle = middle.HasValue ? PaletteColors.Mix(middle.Value, neutral, .05) : null;
        }
        var average = Sample(first, middle, last, .5);
        var surface = PaletteColors.Mix(average, dark ? ColorOf("#151C2A") : Colors.White, .85);
        var button = PaletteColors.EnsureContrast(accent, surface, 3);
        return new Theme(name, category, first, last, surface, button, text, PaletteColors.ReadableOn(button), middle);
    }
    private static Color Sample(Color first, Color? middle, Color last, double progress) => middle.HasValue ? progress < .5 ? PaletteColors.Mix(first, middle.Value, progress * 2) : PaletteColors.Mix(middle.Value, last, (progress - .5) * 2) : PaletteColors.Mix(first, last, progress);
    internal static LinearGradientBrush BackgroundBrush(Theme theme)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        brush.GradientStops.Add(new GradientStop(theme.Background, 0));
        if (theme.Middle.HasValue)
        {
            brush.GradientStops.Add(new GradientStop(theme.Middle.Value, .5));
        }
        brush.GradientStops.Add(new GradientStop(theme.Secondary, 1));
        return brush;
    }
    internal static void Apply(AnytxtPlus.Core.Settings settings)
    {
        var theme = Find(string.IsNullOrEmpty(settings.Theme) ? settings.Dark ? "星河夜色" : "极简白" : settings.Theme, settings.CustomColor, settings.CustomPalettes);
        var app = Application.Current;
        var surface = Color.FromRgb(theme.Surface.R, theme.Surface.G, theme.Surface.B);
        var background = BackgroundBrush(theme);
        background.Opacity = settings.BackgroundOpacity;
        app.Resources["BackgroundBrush"] = background;
        app.Resources["SurfaceBrush"] = new SolidColorBrush(theme.Surface);
        app.Resources["InputBrush"] = new SolidColorBrush(surface);
        app.Resources["TextBrush"] = new SolidColorBrush(theme.Text);
        app.Resources["MutedBrush"] = new SolidColorBrush(Blend(theme.Background, theme.Text, .72));
        app.Resources["BorderBrush"] = new SolidColorBrush(Blend(surface, theme.Accent, .40));
        app.Resources["AccentBrush"] = new SolidColorBrush(theme.Accent);
        app.Resources["AccentTextBrush"] = new SolidColorBrush(theme.AccentText);
        var tint = PaletteColors.ToHsv(theme.Accent);
        var captionHover = PaletteColors.FromHsv(tint.Hue, tint.Saturation * .12, 1);
        var captionPressed = PaletteColors.FromHsv(tint.Hue, tint.Saturation * .38, .93);
        app.Resources["CaptionHoverBrush"] = new SolidColorBrush(captionHover);
        app.Resources["CaptionHoverTextBrush"] = new SolidColorBrush(PaletteColors.ReadableOn(captionHover));
        app.Resources["CaptionPressedBrush"] = new SolidColorBrush(captionPressed);
        app.Resources["CaptionPressedTextBrush"] = new SolidColorBrush(PaletteColors.ReadableOn(captionPressed));
        app.Resources["HoverBrush"] = new SolidColorBrush(Blend(surface, theme.Accent, .18));
        app.Resources["ScrollThumbBrush"] = new SolidColorBrush(Blend(surface, theme.Text, .4));
        app.Resources["PopupBrush"] = new SolidColorBrush(surface);
        foreach (var pair in new[] { ("TextColor", "TextBrush"), ("AccentColor", "AccentBrush"), ("AccentTextColor", "AccentTextBrush"), ("WindowBackground", "BackgroundBrush"), ("SurfaceColor", "SurfaceBrush"), ("InputSurface", "InputBrush"), ("OutlineColor", "BorderBrush"), ("PopupSurface", "PopupBrush"), ("HoverColor", "HoverBrush"), ("ScrollThumb", "ScrollThumbBrush") })
            app.Resources[pair.Item1] = app.Resources[pair.Item2];
    }
    private static Color Blend(Color a, Color b, double amount)
    {
        return Color.FromRgb((byte)(a.R + (b.R - a.R) * amount), (byte)(a.G + (b.G - a.G) * amount), (byte)(a.B + (b.B - a.B) * amount));
    }
}
