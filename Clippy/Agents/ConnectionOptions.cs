using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using Windows.ApplicationModel.DataTransfer;

namespace Clippy.Agents;

internal sealed partial class ConnectionOptions : IDisposable
{
    private readonly AgentManager manager;
    internal Expander View { get; }
    private readonly StackPanel installs = new() { Spacing = 6 };
    private readonly TextBlock status = Label("");
    private readonly TextBlock result = Label("");
    private static TextBlock Label(string text, int size = 14) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };

    private static void SetEnabled(StackPanel panel, bool enabled)
    {
        foreach (var child in panel.Children)
        {
            if (child is Control control) control.IsEnabled = enabled;
            else if (child is StackPanel nested) SetEnabled(nested, enabled);
        }
    }

    private static Button ActionButton(string caption, RoutedEventHandler action)
    {
        var button = new Button { Content = caption };
        button.Click += action;
        return button;
    }

    internal ConnectionOptions(AgentManager manager)
    {
        this.manager = manager;
        var config = manager.Config;
        var codex = new CheckBox { Content = "Codex", IsChecked = config.Codex };
        var open = new CheckBox { Content = "OpenCode", IsChecked = config.OpenCode };
        var jcode = new CheckBox { Content = "JCode · спрашивать перед каждым инструментом", IsChecked = config.JCode };
        var api = new CheckBox { Content = "Локальный API для других программ", IsChecked = config.Api };
        var hosts = new TextBox { Header = "Codex по SSH · один профиль или user@host на строку",
            PlaceholderText = "dev-server", Text = config.Hosts, AcceptsReturn = true, MinHeight = 72 };
        var options = new StackPanel { Spacing = 6 };
        foreach (var control in new UIElement[] { codex, open, jcode, api, hosts }) options.Children.Add(control);
        options.Children.Add(Label("Для локальных hooks нужен Python 3.11+. В JCode пропуск или отсутствие ответа не блокирует инструмент.", 12));
        options.Children.Add(Label("Порт и ключ задаются в ~/.ssh/config. При сохранении включается автоподключение. Удалите строку, чтобы отключить сервер.", 12));
        options.Children.Add(ActionButton("Сохранить подключения", async (_, _) =>
        {
            SetEnabled(options, false);
            try
            {
                await manager.ApplyAsync(new(codex.IsChecked == true, open.IsChecked == true,
                    jcode.IsChecked == true, api.IsChecked == true, hosts.Text));
                UpdateInstallers();
                result.Text = "Для новых подключений установите интеграции ниже.";
            }
            catch (Exception e) { result.Text = e.Message; }
            finally { SetEnabled(options, true); }
        }));
        options.Children.Add(status);
        options.Children.Add(result);
        options.Children.Add(installs);
        View = new Expander { Header = "Agents · Codex, OpenCode, JCode, SSH и API", Content = options,
            HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(4,0,4,12) };
        status.Text = manager.Status;
        manager.Changed += Changed;
        UpdateInstallers();
    }

    private void Changed() => View.DispatcherQueue.TryEnqueue(() => status.Text = manager.Status);

    public void Dispose() => manager.Changed -= Changed;

    private void UpdateInstallers()
    {
        installs.Children.Clear();
        foreach (var name in manager.Config.Enabled())
        {
            if (name == "API")
            {
                installs.Children.Add(ActionButton("Скопировать токен API", (_, _) =>
                {
                    try
                    {
                        var data = new DataPackage();
                        data.SetText(manager.ApiKey);
                        Clipboard.SetContent(data);
                        result.Text = "Токен скопирован · POST http://127.0.0.1:19876/v1/events";
                    }
                    catch (Exception e) { result.Text = e.Message; }
                }));
                continue;
            }
            installs.Children.Add(ActionButton("Установить интеграцию · " + name, async (_, _) =>
            {
                SetEnabled(installs, false);
                result.Text = "Установка…";
                try
                {
                    await manager.InstallAsync(name);
                    result.Text = name + " · перезапустите агент. В Codex проверьте доверие к hooks через /hooks.";
                }
                catch (Exception e) { result.Text = e.Message; }
                finally { SetEnabled(installs, true); }
            }));
        }
    }
}
