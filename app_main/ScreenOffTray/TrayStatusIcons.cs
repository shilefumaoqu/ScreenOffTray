using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ScreenOffTray.Ui
{
    internal sealed class TrayStatusIcons : IDisposable
    {
        private const int Tile = 88;
        private readonly Icon[,] icons = new Icon[4, 4];
        private readonly Bitmap sheet;
        private readonly int size;

        [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
        [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int metric, uint dpi);
        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

        internal TrayStatusIcons()
        {
            size = Math.Max(16, GetSystemMetricsForDpi(49, GetDpiForSystem())); // SM_CXSMICON
            using (var resource = typeof(TrayStatusIcons).Assembly.GetManifestResourceStream("ScreenOffTray.TrayIconSheet.png"))
            using (var image = new Bitmap(resource)) sheet = new Bitmap(image);
        }

        internal Icon Get(TrayStatus status, bool dark, bool solid)
        {
            int row = (dark ? 2 : 0) + (solid ? 1 : 0);
            int column = (int)status;
            if (icons[row, column] != null) return icons[row, column];

            // Copy the tile before resampling so adjacent status colors cannot bleed into this icon.
            using (var tile = sheet.Clone(new Rectangle(column * Tile, row * Tile, Tile, Tile), PixelFormat.Format32bppArgb))
            using (var result = new Bitmap(size, size, PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(result))
            using (var edges = new ImageAttributes()) {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                edges.SetWrapMode(WrapMode.TileFlipXY);
                graphics.DrawImage(tile, new Rectangle(0, 0, size, size), 0, 0, Tile, Tile, GraphicsUnit.Pixel, edges);
                IntPtr handle = result.GetHicon();
                try {
                    using (var borrowed = Icon.FromHandle(handle)) icons[row, column] = (Icon)borrowed.Clone();
                } finally { DestroyIcon(handle); }
            }
            return icons[row, column];
        }

        public void Dispose()
        {
            foreach (Icon icon in icons) if (icon != null) icon.Dispose();
            sheet.Dispose();
        }
    }
}
