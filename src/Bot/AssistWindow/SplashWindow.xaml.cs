using System;
using System.Windows;
using System.Windows.Media.Animation;
using Bot.UpdateNs;

namespace Bot.AssistWindow
{
    public partial class SplashWindow : Window
    {
        public string ReleaseVersion { get; private set; }

        public SplashWindow()
        {
            ReleaseVersion = "v" + BotUpdateService.CurrentVersion;
            InitializeComponent();
            DataContext = this;
            Loaded += SplashWindow_Loaded;
        }

        private void SplashWindow_Loaded(object sender, RoutedEventArgs e)
        {
            var entrance = TryFindResource("Entrance") as Storyboard;
            if (entrance != null) entrance.Begin(this);
        }
    }
}