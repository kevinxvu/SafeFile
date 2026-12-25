using System;
using Avalonia;
using Avalonia.Controls;

namespace SafeFile.Views
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            FitToScreen();
        }

        /// <summary>
        /// Shrinks the window when the screen's work area is smaller than the
        /// default size, such as a Full HD screen scaled to 150%.
        /// </summary>
        private void FitToScreen()
        {
            if (WindowState != WindowState.Normal ||
                Screens.ScreenFromWindow(this) is not { } screen)
                return;

            var area = screen.WorkingArea;
            var frame = FrameSize ?? ClientSize;
            var availableWidth = area.Width / screen.Scaling;
            var availableHeight = area.Height / screen.Scaling;
            if (frame.Width <= availableWidth && frame.Height <= availableHeight)
                return;

            // The frame is larger than the client area by the title bar and borders.
            var width = Math.Min(frame.Width, availableWidth);
            var height = Math.Min(frame.Height, availableHeight);
            Width = Math.Max(MinWidth, width - (frame.Width - ClientSize.Width));
            Height = Math.Max(MinHeight, height - (frame.Height - ClientSize.Height));
            Position = new PixelPoint(
                area.X + (int)((area.Width - width * screen.Scaling) / 2),
                area.Y + (int)((area.Height - height * screen.Scaling) / 2));
        }
    }
}
