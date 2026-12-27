using Microsoft.Win32;
using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.Shell;

namespace NyoCoder
{
    internal sealed class ImageViewer : Window
    {
        private readonly byte[] _bytes;
        private readonly string _extension;

        internal ImageViewer(Window owner, byte[] bytes)
        {
            Title = "Image Viewer";
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            PreviewKeyDown += Window_PreviewKeyDown;
            SetResourceReference(BackgroundProperty, VsBrushes.WindowKey);
            var layout = new DockPanel();
            var toolbar = new DockPanel { Margin = new Thickness(8) };
            DockPanel.SetDock(toolbar, Dock.Bottom);
            layout.Children.Add(toolbar);
            var save = new Button { Content = "_Save As...", Padding = new Thickness(12, 4, 12, 4) };
            save.Click += SaveAs_Click;
            DockPanel.SetDock(save, Dock.Right);
            toolbar.Children.Add(save);
            var info = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            info.SetResourceReference(ForegroundProperty, VsBrushes.WindowTextKey);
            toolbar.Children.Add(info);
            var picture = new Image { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
            layout.Children.Add(picture);
            Content = layout;
            Owner = owner;
            Width = Math.Min(960, SystemParameters.WorkArea.Width * 0.9);
            Height = Math.Min(720, SystemParameters.WorkArea.Height * 0.9);

            _bytes = bytes;
            var bitmap = ImagePreview.Decode(bytes, false);
            _extension = Extension(bytes);
            picture.Source = bitmap;
            info.Text = string.Format("{0} \u00D7 {1}   {2}   {3:N0} bytes",
                bitmap.PixelWidth, bitmap.PixelHeight, _extension.ToUpperInvariant(), bytes.Length);
        }

        private void SaveAs_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                FileName = "image." + _extension,
                DefaultExt = "." + _extension,
                Filter = "Image (*." + _extension + ")|*." + _extension
            };
            if (dialog.ShowDialog(this) != true) return;
            try { File.WriteAllBytes(dialog.FileName, _bytes); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Save Image"); }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) Close();
        }

        private static string Extension(byte[] bytes)
        {
            if (bytes[0] == 0xff) return "jpg";
            if (bytes[0] == 0x89) return "png";
            if (bytes[0] == 'G') return "gif";
            if (bytes[0] == 'B') return "bmp";
            if (bytes[0] == 'I' || bytes[0] == 'M') return "tif";
            return "bin";
        }
    }
}
