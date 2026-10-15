using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CallRecording.Views
{
    public class MarkerWindow : Window
    {
        private readonly Ellipse marker;

        public MarkerWindow()
        {
            // 设置窗口属性
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;

            // 这是个纯视觉的覆盖层，不该抢焦点也不该参与命中测试：
            // 它 Topmost 且铺满整屏，一旦哪条路径漏关，抢焦点会把主窗口压下去，
            // 参与命中测试则会把落点那一小块屏幕的点击吃掉。
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;

            // 覆盖整个屏幕
            Width = SystemParameters.PrimaryScreenWidth;
            Height = SystemParameters.PrimaryScreenHeight;
            Left = 0;
            Top = 0;

            // 创建标记
            var canvas = new Canvas();
            marker = new Ellipse
            {
                Width = 20,
                Height = 20,
                Stroke = Brushes.Orange,
                StrokeThickness = 2
            };
            canvas.Children.Add(marker);
            Content = canvas;
        }

        public void UpdatePosition(double x, double y)
        {
            // 更新标记位置
            Canvas.SetLeft(marker, x - 10);
            Canvas.SetTop(marker, y - 10);
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
        }
    }
}