using System;
using Microsoft.Gaming.XboxGameBar;
using Windows.ApplicationModel.Activation;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace FairyStereoWidget
{
    sealed partial class App : Application
    {
        public App() { InitializeComponent(); }

        // Keep the widget alive on its own window. Ordinary launches also get
        // a usable page even if Game Bar has not activated this extension.
        static void OpenPage(Window window, XboxGameBarWidgetActivatedEventArgs activation)
        {
            try
            {
                var frame = new Frame();
                window.Content = frame;
                XboxGameBarWidget host = null;
                if (activation != null)
                {
                    host = new XboxGameBarWidget(activation, window.CoreWindow, frame);
                    window.Closed += (s, e) => { host = null; };
                }
                if (!frame.Navigate(typeof(StereoPage), host))
                    throw new InvalidOperationException("StereoPage");
            }
            catch (Exception error)
            {
                // An opaque error card is still readable in a transparent overlay.
                window.Content = new Border {
                    Background = new SolidColorBrush(Color.FromArgb(255, 15, 23, 38)),
                    Padding = new Thickness(20),
                    Child = new TextBlock {
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 247, 250)),
                        TextWrapping = TextWrapping.Wrap,
                        Text = "立体声方向未能打开。\n请关闭窗口后从开始菜单重新打开「立体声方向」。\n错误代码 0x"
                             + error.HResult.ToString("X8")
                    }
                };
            }
            window.Activate();
        }

        static bool RestorePage(Window window)
        {
            var frame = window.Content as Frame;
            var page = frame == null ? null : frame.Content as StereoPage;
            if (page == null) return false;
            page.SyncPinnedMode();
            window.Activate();
            return true;
        }

        protected override void OnActivated(IActivatedEventArgs args)
        {
            var protocol = args as IProtocolActivatedEventArgs;
            var wa = args as XboxGameBarWidgetActivatedEventArgs;
            if (args.Kind != ActivationKind.Protocol || protocol == null ||
                protocol.Uri == null || protocol.Uri.Scheme != "ms-gamebarwidget" ||
                wa == null || wa.AppExtensionId != "Stereo")
                return;

            var window = Window.Current;
            if (wa.IsLaunchActivation) OpenPage(window, wa);
            else if (!RestorePage(window) && window.Content != null) window.Activate();
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            if (e.PrelaunchActivated) return;
            var window = Window.Current;
            if (!RestorePage(window)) OpenPage(window, null);
        }
    }
}
