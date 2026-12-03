using BotLib;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace Bot.Knowledge
{
    /// <summary>
    /// Installs the privacy-safe audit hooks for the Knowledge V2 settings page.
    /// Knowledge creation remains available through the structured record editor;
    /// no AI one-sentence input or dynamically injected toolbar is added.
    /// </summary>
    internal static class KnowledgeV2OperatorUiBridge
    {
        public static void Initialize()
        {
            KnowledgeV2SettingsOperationAudit.Initialize();
        }

        internal static string Safe(string value, int max)
        {
            value = (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            while (value.Contains("  ")) value = value.Replace("  ", " ");
            return value.Length <= max ? value : value.Substring(0, max) + "...";
        }
    }

    /// <summary>
    /// Central routed-event audit for every operator action exposed by the Knowledge Center V2
    /// Settings page. It intentionally records only setting names, numeric/mode values and result
    /// status; no API keys, passwords, prompt bodies or complete knowledge content are logged.
    /// </summary>
    internal static class KnowledgeV2SettingsOperationAudit
    {
        private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static int _initialized;

        public static void Initialize()
        {
            if (Interlocked.Exchange(ref _initialized, 1) != 0) return;
            EventManager.RegisterClassHandler(typeof(KnowledgeV2SettingsPage), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(OnLoaded), true);
            EventManager.RegisterClassHandler(typeof(KnowledgeV2SettingsPage), ButtonBase.ClickEvent,
                new RoutedEventHandler(OnButtonClick), true);
            EventManager.RegisterClassHandler(typeof(KnowledgeV2SettingsPage), ToggleButton.CheckedEvent,
                new RoutedEventHandler(OnToggleChanged), true);
            EventManager.RegisterClassHandler(typeof(KnowledgeV2SettingsPage), ToggleButton.UncheckedEvent,
                new RoutedEventHandler(OnToggleChanged), true);
            EventManager.RegisterClassHandler(typeof(KnowledgeV2SettingsPage), Selector.SelectionChangedEvent,
                new SelectionChangedEventHandler(OnSelectionChanged), true);
            EventManager.RegisterClassHandler(typeof(KnowledgeV2SettingsPage), TextBoxBase.TextChangedEvent,
                new TextChangedEventHandler(OnTextChanged), true);
        }

        private static void OnLoaded(object sender, RoutedEventArgs e)
        {
            var page = sender as KnowledgeV2SettingsPage;
            if (page == null || !ReferenceEquals(e.OriginalSource, page)) return;
            Log.Info("KnowledgeV2 设置页打开: seller=" + Seller(page));
            ScheduleSnapshot(page, "loaded");
        }

        private static void OnButtonClick(object sender, RoutedEventArgs e)
        {
            var page = sender as KnowledgeV2SettingsPage;
            if (page == null) return;
            var button = e.Source as Button;
            if (button == null) return;
            var action = Convert.ToString(button.Content) ?? string.Empty;
            Log.Info("KnowledgeV2 设置操作: action=button_click, control=" + KnowledgeV2OperatorUiBridge.Safe(action, 80)
                + ", seller=" + Seller(page) + ", values=" + Values(page));
            ScheduleSnapshot(page, "button_result:" + action);
        }

        private static void OnToggleChanged(object sender, RoutedEventArgs e)
        {
            var page = sender as KnowledgeV2SettingsPage;
            var check = e.Source as CheckBox;
            if (page == null || check == null) return;
            Log.Info("KnowledgeV2 设置操作: action=toggle, control="
                + KnowledgeV2OperatorUiBridge.Safe(Convert.ToString(check.Content), 80)
                + ", value=" + (check.IsChecked == true ? "true" : "false")
                + ", seller=" + Seller(page));
        }

        private static void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var page = sender as KnowledgeV2SettingsPage;
            var combo = e.Source as ComboBox;
            if (page == null || combo == null || !ReferenceEquals(combo, Field<ComboBox>(page, "_mode"))) return;
            Log.Info("KnowledgeV2 设置操作: action=selection_changed, control=运行模式, value="
                + KnowledgeV2OperatorUiBridge.Safe(combo.Text, 80) + ", seller=" + Seller(page));
        }

        private static void OnTextChanged(object sender, TextChangedEventArgs e)
        {
            var page = sender as KnowledgeV2SettingsPage;
            var text = e.Source as TextBox;
            if (page == null || text == null) return;
            var field = ReferenceEquals(text, Field<TextBox>(page, "_threshold")) ? "本地直答匹配阈值"
                : ReferenceEquals(text, Field<TextBox>(page, "_confidence")) ? "最低知识可信度"
                : string.Empty;
            if (field.Length == 0) return;
            Log.Info("KnowledgeV2 设置操作: action=text_changed, control=" + field
                + ", value=" + KnowledgeV2OperatorUiBridge.Safe(text.Text, 40)
                + ", seller=" + Seller(page));
        }

        private static void ScheduleSnapshot(KnowledgeV2SettingsPage page, string stage)
        {
            if (page == null) return;
            page.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                try
                {
                    var stats = Field<TextBlock>(page, "_stats");
                    Log.Info("KnowledgeV2 设置状态: stage=" + KnowledgeV2OperatorUiBridge.Safe(stage, 100)
                        + ", seller=" + Seller(page)
                        + ", values=" + Values(page)
                        + ", result=" + KnowledgeV2OperatorUiBridge.Safe(stats == null ? string.Empty : stats.Text, 260));
                }
                catch (Exception ex)
                {
                    Log.Info("KnowledgeV2 设置状态日志失败: stage=" + KnowledgeV2OperatorUiBridge.Safe(stage, 100)
                        + ", error=" + KnowledgeV2OperatorUiBridge.Safe(ex.Message, 200));
                }
            }));
        }

        private static string Values(KnowledgeV2SettingsPage page)
        {
            var enabled = Field<CheckBox>(page, "_enabled");
            var mode = Field<ComboBox>(page, "_mode");
            var threshold = Field<TextBox>(page, "_threshold");
            var confidence = Field<TextBox>(page, "_confidence");
            return "enabled=" + (enabled != null && enabled.IsChecked == true ? "true" : "false")
                + ", mode=" + KnowledgeV2OperatorUiBridge.Safe(mode == null ? string.Empty : mode.Text, 50)
                + ", threshold=" + KnowledgeV2OperatorUiBridge.Safe(threshold == null ? string.Empty : threshold.Text, 30)
                + ", minConfidence=" + KnowledgeV2OperatorUiBridge.Safe(confidence == null ? string.Empty : confidence.Text, 30);
        }

        private static string Seller(KnowledgeV2SettingsPage page)
        {
            var value = FieldValue(page, "_seller");
            return KnowledgeV2OperatorUiBridge.Safe(Convert.ToString(value), 80);
        }

        private static T Field<T>(KnowledgeV2SettingsPage page, string name) where T : class
        {
            return FieldValue(page, name) as T;
        }

        private static object FieldValue(KnowledgeV2SettingsPage page, string name)
        {
            if (page == null) return null;
            var field = typeof(KnowledgeV2SettingsPage).GetField(name, PrivateInstance);
            return field == null ? null : field.GetValue(page);
        }
    }
}
