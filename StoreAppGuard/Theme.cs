using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;

namespace StoreAppGuard
{
    // ============================================================
    //  Theme: a light and a dark palette, following the Windows app theme.
    //  The acrylic backdrop is tinted by the system according to the same setting,
    //  so the window palette must follow it too.
    // ============================================================
    internal sealed class Palette
    {
        internal bool Dark;
        internal string Accent, AccentText, OnAccent, T1, T2, T3, CardBorder, Hover, Control, ControlBorder, ControlPressed;
        internal string SegOn, Track, Thumb, Divider, MenuBg, MenuBorder, Veil, NavBg, Success, SuccessBg, Caution, CautionBg;
        internal string Critical, CriticalBg, Neutral, NeutralBg, Info, InfoBg, Ok, Warn, Err, CaptionClose, GlowA, GlowB;
    }

    internal static class Theme
    {
        internal const string HomePage = "https://github.com/LceAn/FixStoreApps";
        internal const string ReleasesApi = "https://api.github.com/repos/LceAn/FixStoreApps/releases/latest";

        internal static Palette Current { get; private set; }

        private static string Hex(Color c)
        {
            return "#" + c.A.ToString("X2") + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }

        private static double Lum(Color c)
        {
            return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        }

        private static string On(Color c)
        {
            return Lum(c) > 0.52 ? "#FF141414" : "#FFFFFFFF";
        }

        private static Color Shade(Color c, double k)
        {
            return Color.FromRgb((byte)Math.Round(c.R * k), (byte)Math.Round(c.G * k), (byte)Math.Round(c.B * k));
        }

        private static Color Tint(Color c, double k)
        {
            return Color.FromRgb((byte)Math.Round(c.R + (255 - c.R) * k), (byte)Math.Round(c.G + (255 - c.G) * k),
                (byte)Math.Round(c.B + (255 - c.B) * k));
        }

        /// <summary>测试用: --dark 参数强制使用深色配色 (此时不用系统背景材质, 窗口底色不透明).</summary>
        internal static bool ForceDark;

        internal static bool SystemIsDark()
        {
            if (ForceDark) return true;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v != null && (int)v == 0;
                }
            }
            catch { return false; }
        }

        /// <summary>「透明效果」系统设置 (关闭后亚克力/云母不可用).</summary>
        internal static bool TransparencyEnabled()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("EnableTransparency");
                    return v == null || (int)v != 0;
                }
            }
            catch { return true; }
        }

        internal static Color SystemAccent()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM"))
                {
                    object v = k == null ? null : k.GetValue("AccentColor");
                    if (v != null)
                    {
                        // 存储格式是 0xAABBGGRR
                        uint raw = unchecked((uint)(int)v);
                        return Color.FromRgb((byte)(raw & 0xFF), (byte)((raw >> 8) & 0xFF), (byte)((raw >> 16) & 0xFF));
                    }
                }
            }
            catch { }
            return Color.FromRgb(0x00, 0x67, 0xC0);
        }

        private static Palette Build(bool dark)
        {
            Palette p = new Palette();
            p.Dark = dark;
            Color acc = SystemAccent();
            if (dark && Lum(acc) < 0.30) acc = Tint(acc, 0.40);      // 深色主题下强调色太暗就看不清
            p.Accent = Hex(acc); p.OnAccent = On(acc);
            // 当文字用的强调色: 浅色下要够深, 深色下要够浅
            p.AccentText = dark ? Hex(Tint(acc, 0.50)) : Hex(Shade(acc, 0.62));
            if (!dark)
            {
                p.T1 = "#E4000000"; p.T2 = "#9E000000"; p.T3 = "#72000000";
                p.CardBorder = "#1F000000"; p.Hover = "#8CFFFFFF";
                p.Control = "#B3FFFFFF"; p.ControlBorder = "#26000000"; p.ControlPressed = "#99FFFFFF";
                p.SegOn = "#F2FFFFFF"; p.Track = "#26000000"; p.Thumb = "#59000000"; p.Divider = "#14000000";
                p.MenuBg = "#F7FFFFFF"; p.MenuBorder = "#1F000000"; p.Veil = "#2EFFFFFF"; p.NavBg = "#40FFFFFF";
                p.Success = "#FF0F7B0F"; p.SuccessBg = "#1A107C10";
                p.Caution = "#FF9A5B00"; p.CautionBg = "#26BC5A09";
                p.Critical = "#FFB10E1C"; p.CriticalBg = "#26C42B1C";
                p.Neutral = "#FF4A5561"; p.NeutralBg = "#14000000";
                p.Info = "#FF005FB8"; p.InfoBg = "#1A0067C0";
                p.Ok = "#FF0F7B0F"; p.Warn = "#FF9A5B00"; p.Err = "#FFB10E1C";
                p.CaptionClose = "#FFC42B1C";
                p.GlowA = "#6E8FB8FF"; p.GlowB = "#69D3A6FF";
            }
            else
            {
                p.T1 = "#F2FFFFFF"; p.T2 = "#C2FFFFFF"; p.T3 = "#8AFFFFFF";
                p.CardBorder = "#1FFFFFFF"; p.Hover = "#2BFFFFFF";
                p.Control = "#26FFFFFF"; p.ControlBorder = "#24FFFFFF"; p.ControlPressed = "#1AFFFFFF";
                p.SegOn = "#4DFFFFFF"; p.Track = "#26FFFFFF"; p.Thumb = "#80FFFFFF"; p.Divider = "#14FFFFFF";
                p.MenuBg = "#F72B2B2B"; p.MenuBorder = "#26FFFFFF"; p.Veil = "#40000000"; p.NavBg = "#14FFFFFF";
                p.Success = "#FF6CCB5F"; p.SuccessBg = "#2658B34C";
                p.Caution = "#FFFFC24B"; p.CautionBg = "#26C8951C";
                p.Critical = "#FFFF99A4"; p.CriticalBg = "#26C42B1C";
                p.Neutral = "#FFC7CDD6"; p.NeutralBg = "#14FFFFFF";
                p.Info = "#FF60CDFF"; p.InfoBg = "#260067C0";
                p.Ok = "#FF6CCB5F"; p.Warn = "#FFFFC24B"; p.Err = "#FFFF99A4";
                p.CaptionClose = "#FFE81123";
                p.GlowA = "#5C3B6FE0"; p.GlowB = "#528A4BE0";
            }
            return p;
        }

        private static string FallbackBrush(bool dark)
        {
            return dark
                ? "<LinearGradientBrush x:Key=\"FallbackBrush\" StartPoint=\"0,0\" EndPoint=\"1,1\"><GradientStop Color=\"#FF26262E\" Offset=\"0\" /><GradientStop Color=\"#FF16161B\" Offset=\"1\" /></LinearGradientBrush>"
                // 不透明时底色要偏灰一点, 半透明的白色卡片才看得出层次
                : "<LinearGradientBrush x:Key=\"FallbackBrush\" StartPoint=\"0,0\" EndPoint=\"1,1\"><GradientStop Color=\"#FFEDF0F8\" Offset=\"0\" /><GradientStop Color=\"#FFDFE5F2\" Offset=\"1\" /></LinearGradientBrush>";
        }

        private static readonly string[] Keys =
        {
            "Accent", "AccentText", "OnAccent", "T1", "T2", "T3", "CardBorder", "Hover", "Control", "ControlBorder", "ControlPressed",
            "SegOn", "Track", "Thumb", "Divider", "MenuBg", "MenuBorder", "Veil", "NavBg", "Success", "SuccessBg", "Caution", "CautionBg",
            "Critical", "CriticalBg", "Neutral", "NeutralBg", "Info", "InfoBg", "Ok", "Warn", "Err", "CaptionClose", "GlowA", "GlowB"
        };

        // 卡片是一层带光泽的玻璃: 左上亮、右下暗 (渐变画刷, 其余画刷都是纯色)
        private static string CardBrush(bool dark)
        {
            return dark
                ? "<LinearGradientBrush po:Freeze=\"True\" x:Key=\"CardBrush\" StartPoint=\"0,0\" EndPoint=\"1,1\"><GradientStop Color=\"#33FFFFFF\" Offset=\"0\" /><GradientStop Color=\"#14FFFFFF\" Offset=\"1\" /></LinearGradientBrush>"
                : "<LinearGradientBrush po:Freeze=\"True\" x:Key=\"CardBrush\" StartPoint=\"0,0\" EndPoint=\"1,1\"><GradientStop Color=\"#99FFFFFF\" Offset=\"0\" /><GradientStop Color=\"#59FFFFFF\" Offset=\"1\" /></LinearGradientBrush>";
        }

        /// <summary>读取内嵌的 Theme.xaml, 把画刷注入占位处, 得到一份自包含的资源字典.</summary>
        private static ResourceDictionary BuildDictionary(Palette p)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string k in Keys)
                sb.Append("<SolidColorBrush po:Freeze=\"True\" x:Key=\"").Append(k).Append("Brush\" Color=\"")
                  .Append((string)typeof(Palette).GetField(k, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(p))
                  .Append("\" />");
            sb.Append(FallbackBrush(p.Dark));
            sb.Append(CardBrush(p.Dark));
            string xaml = LoadXaml("Theme.xaml").Replace("<!--BRUSHES-->", sb.ToString());
            return (ResourceDictionary)XamlReader.Parse(xaml);
        }

        internal static string LoadXaml(string name)
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("StoreAppGuard." + name))
            {
                if (s == null) throw new InvalidOperationException("缺少内嵌资源 " + name);
                using (StreamReader r = new StreamReader(s, System.Text.Encoding.UTF8))
                    return r.ReadToEnd();
            }
        }

        /// <summary>生成 (并缓存) 指定主题的资源字典.</summary>
        internal static ResourceDictionary Make(bool dark)
        {
            Palette p = Build(dark);
            ResourceDictionary d = BuildDictionary(p);
            d["__Dark"] = dark;
            return d;
        }

        internal static void Apply(bool dark)
        {
            ResourceDictionary d = Make(dark);
            Current = Build(dark);
            Application.Current.Resources = d;
        }

        internal static Brush GetBrush(string key)
        {
            Brush b = Application.Current.TryFindResource(key + "Brush") as Brush;
            if (b == null) b = Brushes.Magenta;   // 缺资源时一眼可见
            return b;
        }

        internal static Color GetColor(string key)
        {
            SolidColorBrush s = Application.Current.TryFindResource(key + "Brush") as SolidColorBrush;
            return s == null ? Colors.Magenta : s.Color;
        }
    }
}
