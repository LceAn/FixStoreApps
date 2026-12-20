using System;
using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace StoreAppGuard
{
    // ============================================================
    //  The logo. assets\LogoArt.cs draws it, assets\make-logo.ps1 writes the files:
    //    app.ico       the exe's icon (Explorer, taskbar, shortcuts)
    //    app-logo.png  embedded resource, decoded here for the window icon and for inline use
    // ============================================================
    internal static class Art
    {
        private static BitmapSource mark, logo;

        /// <summary>标题栏里的小 logo</summary>
        internal static ImageSource Mark { get { return mark ?? (mark = Load(72)); } }

        /// <summary>窗口图标 (任务栏 / Alt+Tab) 和「关于」卡片里的大图</summary>
        internal static ImageSource Logo { get { return logo ?? (logo = Load(256)); } }

        private static BitmapSource Load(int pixels)
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("StoreAppGuard.Logo.png"))
                {
                    if (s == null) return null;
                    BitmapImage b = new BitmapImage();
                    b.BeginInit();
                    b.CacheOption = BitmapCacheOption.OnLoad;      // the stream is closed right after this
                    b.DecodePixelWidth = pixels;
                    b.StreamSource = s;
                    b.EndInit();
                    b.Freeze();
                    return b;
                }
            }
            catch { return null; }
        }
    }
}
