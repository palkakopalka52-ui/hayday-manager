using System;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FarmDesk
{
    internal static class Theme
    {
        public static readonly Brush Canvas = Brush("#13161A");
        public static readonly Brush Paper = Brush("#1B1F24");
        public static readonly Brush Ink = Brush("#F2F5F7");
        public static readonly Brush Soft = Brush("#AEB9C4");
        public static readonly Brush Line = Brush("#343D46");
        public static readonly Brush Green = Brush("#7BE1A8");
        public static readonly Brush GreenLight = Brush("#294535");
        public static readonly Brush Red = Brush("#FB8D95");
        public static readonly Brush RedLight = Brush("#4D282E");
        public static readonly Brush Dark = Brush("#0B0E11");
        public static readonly Brush Shade = Brush("#2A3138");

        private static readonly ControlTemplate RoundedButton = (ControlTemplate)XamlReader.Parse(
            "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' " +
            "TargetType='Button'><Border x:Name='surface' CornerRadius='9' BorderThickness='{TemplateBinding BorderThickness}' " +
            "BorderBrush='{TemplateBinding BorderBrush}' Background='{TemplateBinding Background}' Padding='{TemplateBinding Padding}'>" +
            "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center' RecognizesAccessKey='False'/>" +
            "</Border><ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'>" +
            "<Setter TargetName='surface' Property='Opacity' Value='0.83'/></Trigger>" +
            "<Trigger Property='IsPressed' Value='True'><Setter TargetName='surface' Property='Opacity' Value='0.64'/></Trigger>" +
            "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='surface' Property='Opacity' Value='0.42'/></Trigger>" +
            "</ControlTemplate.Triggers></ControlTemplate>");

        public static Brush Brush(string hex)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        public static TextBlock Text(string value, double size, Brush color, bool bold = false)
        {
            return new TextBlock
            {
                Text = value, FontSize = size, Foreground = color,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        public static Button Button(string text, Brush background, Brush foreground, RoutedEventHandler click)
        {
            var button = new Button
            {
                Content = text, Background = background, Foreground = foreground,
                Padding = new Thickness(13, 8, 13, 8), MinHeight = 34,
                FontSize = 13, FontWeight = FontWeights.SemiBold,
                BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand,
                Template = RoundedButton, Margin = new Thickness(0, 0, 7, 0)
            };
            if (click != null) button.Click += click;
            return button;
        }

        public static Button IconButton(string geometry, string label, RoutedEventHandler click)
        {
            var icon = new Canvas { Width = 16, Height = 16, IsHitTestVisible = false };
            icon.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(geometry), Stroke = Ink, StrokeThickness = 1.65,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            });
            Button button = Button("", Shade, Ink, click);
            button.Content = icon;
            button.Width = button.Height = 34;
            button.Padding = button.Margin = new Thickness(0);
            button.ToolTip = label;
            AutomationProperties.SetName(button, label);
            return button;
        }

        public static Border Card(UIElement content, Brush background, double radius, double padding)
        {
            return new Border
            {
                Background = background, CornerRadius = new CornerRadius(radius),
                Padding = new Thickness(padding), Child = content
            };
        }

        public static UIElement Gap(double height) { return new Border { Height = height }; }

        public static BitmapSource Image(System.Drawing.Bitmap bitmap)
        {
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                stream.Position = 0;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
        }
    }
}
