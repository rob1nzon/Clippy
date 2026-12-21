using Clippy.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using Windows.ApplicationModel.DataTransfer;
using WinUIEx;

namespace Clippy.Agents;

internal sealed partial class Dashboard : WindowEx
{
    private readonly AgentManager manager;
    private readonly VoiceInputController voice = App.Current.Services.GetRequiredService<VoiceInputController>();
    private readonly StackPanel cards = new() { Spacing = 16 };
    private readonly StackPanel sessions = new() { Spacing = 6 };
    private readonly StackPanel installs = new() { Spacing = 6 };
    private readonly TextBlock status = Label("");
    private readonly TextBlock result = Label("");
    private readonly Dictionary<AgentItem, StackPanel> active = new();
    private AgentItem recording;
    private bool closed;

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

    internal Dashboard(AgentManager manager)
    {
        this.manager = manager;
        Title = "Clippy · Agents";
        Width = 640;
        Height = 760;
        MinWidth = 480;
        var panel = new StackPanel { Padding = new Thickness(22), Spacing = 10 };
        Content = new ScrollViewer { Content = panel };
        panel.Children.Add(Label("Запросы", 22));
        panel.Children.Add(cards);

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
        panel.Children.Add(new Expander { Header = "Подключения и API", Content = options,
            HorizontalAlignment = HorizontalAlignment.Stretch, IsExpanded = !config.Enabled().Any() });
        panel.Children.Add(Label("Последние сессии", 18));
        panel.Children.Add(sessions);
        manager.Changed += Changed;
        Closed += (_, _) =>
        {
            closed = true;
            manager.Changed -= Changed;
            if (recording != null) voice.Cancel();
        };
        UpdateInstallers();
        Update();
    }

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

    private void Changed() => DispatcherQueue.TryEnqueue(() => { if (!closed) Update(); });

    private void Update()
    {
        status.Text = manager.Status;
        var items = manager.Items;
        foreach (var item in active.Keys.Except(items).ToArray())
        {
            if (recording == item) voice.Cancel();
            cards.Children.Remove(active[item]);
            active.Remove(item);
        }
        foreach (var item in items.Reverse().Where(x => x.Pending != null && !active.ContainsKey(x)))
        {
            var card = Card(item);
            active.Add(item, card);
            cards.Children.Add(card);
        }
        sessions.Children.Clear();
        if (items.Length == 0) sessions.Children.Add(Label("Событий пока нет", 13));
        foreach (var item in items.Where(x => x.Pending == null))
        {
            var d = item.Data;
            sessions.Children.Add(Label($"{item.Time:HH:mm} · {item.Source} · {d.State} · {d.Directory} · {d.Session}\n{d.Text}", 13));
        }
    }

    private StackPanel Card(AgentItem item)
    {
        var d = item.Data;
        var question = d.State == "question";
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Label($"{item.Source} · {item.Time:HH:mm:ss} · {d.Session}", 16));
        if (!string.IsNullOrEmpty(d.Directory)) panel.Children.Add(Label(d.Directory, 13));
        panel.Children.Add(new ScrollViewer { MaxHeight = 220, Content = Label(d.Text) });
        var draft = new TextBox { PlaceholderText = question ? "Ответ" : "Комментарий при отказе",
            MaxLength = 1000, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
        var info = Label("", 12);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (item.Source == "JCode")
            panel.Children.Add(Label("Дополнительная проверка JCode. Пропуск или тайм-аут не блокирует инструмент.", 12));
        panel.Children.Add(draft);
        row.Children.Add(ActionButton("🎙", async (sender, _) =>
        {
            if (recording == item) { voice.StopRecording(); return; }
            if (voice.IsBusy) { info.Text = "Микрофон занят."; return; }
            var button = (Button)sender;
            recording = item;
            button.Content = "Стоп";
            info.Text = "Говорите и нажмите «Стоп».";
            await voice.StartAsync(text => draft.Text = VoiceInputController.AppendToDraft(draft.Text, text));
            info.Text = string.IsNullOrEmpty(voice.Status) ? "Проверьте голосовой ввод в настройках." : voice.Status;
            recording = null;
            button.Content = "🎙";
        }));
        void Reply(string decision)
        {
            if (recording == item) { info.Text = "Завершите запись."; return; }
            if (decision == "answer" && string.IsNullOrWhiteSpace(draft.Text)) { info.Text = "Введите ответ."; return; }
            if (decision == "allow" && draft.Text.Length > 0) { info.Text = "Комментарий передаётся только при отказе. Очистите поле для разрешения."; return; }
            SetEnabled(row, false);
            if (!item.Pending.TrySetResult(new(decision, decision is "deny" or "answer" ? draft.Text : "")))
                info.Text = "Запрос уже закрыт.";
        }
        if (question) row.Children.Add(ActionButton("Отправить", (_, _) => Reply("answer")));
        else
        {
            row.Children.Add(ActionButton("Разрешить", (_, _) => Reply("allow")));
            row.Children.Add(ActionButton("Отклонить", (_, _) => Reply("deny")));
        }
        row.Children.Add(ActionButton("Пропустить", (_, _) => Reply("defer")));
        panel.Children.Add(row);
        panel.Children.Add(info);
        return panel;
    }
}
