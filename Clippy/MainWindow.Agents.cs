using Clippy.Agents;
using Clippy.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Linq;

namespace Clippy;

public sealed partial class MainWindow
{
    private readonly AgentQueue requests = new();
    private AgentItem agentRecording;
    private bool sessionsOpen;

    private void AgentsChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!isClosed) RenderAgents();
    });

    private void Agents_Click(object sender, RoutedEventArgs e)
    {
        sessionsOpen = true;
        requests.Minimized = false;
        RenderAgents();
    }

    private void CollapseAgent_Click(object sender, RoutedEventArgs e)
    {
        sessionsOpen = false;
        requests.Minimized = true;
        if (agentRecording != null) voice.Cancel();
        RenderAgents();
    }

    private void NextAgent_Click(object sender, RoutedEventArgs e) => RenderAgents(true);

    private void RenderAgents(bool advance = false)
    {
        var items = App.Current.Agents.Items;
        var changed = requests.Update(items, advance, AgentDraft.Text);
        var next = requests.Current;
        if (changed)
        {
            if (agentRecording != null) voice.Cancel();
            sessionsOpen = false;
            AgentDraft.Text = requests.Draft;
            AgentFeedback("");
            AgentDetails.ChangeView(null, 0, null, true);
            AgentScroll.ChangeView(null, 0, null, true);
            AgentActions.Visibility = Visibility.Visible;
            AgentRaw.IsExpanded = false;
            if (next == null) AgentJson.Text = AgentCommand.Text = AgentText.Text = AgentLocation.Text = "";
            else
            {
                var data = next.Data;
                var question = data.State == "question";
                AgentLocation.Text = string.Join("\n", new[] { data.Directory, data.Session }.Where(x => !string.IsNullOrEmpty(x)));
                var preview = AgentPreview.Parse(data.Text);
                AgentText.Text = preview.Description;
                AgentText.Visibility = BtoV(preview.Description.Length > 0);
                AgentCommand.Text = preview.Action;
                AgentActionBox.Visibility = BtoV(preview.Action.Length > 0);
                AgentJson.Text = preview.Details;
                AgentRaw.Visibility = BtoV(preview.Details.Length > 0);
                AgentWarning.Visibility = BtoV(next.Source == "JCode");
                AgentDraft.PlaceholderText = question ? "Ответ" : "Комментарий при отказе";
                AgentAllow.Content = question ? "Отправить" : "Разрешить";
                AgentDeny.Visibility = BtoV(!question);
            }
        }

        var visible = next != null || sessionsOpen;
        AgentAlert.Visibility = BtoV(visible);
        AgentCollapsed.Visibility = BtoV(requests.Minimized && next != null);
        AgentBubble.Visibility = BtoV(visible && !requests.Minimized);
        AgentRequest.Visibility = BtoV(next != null);
        AgentSessions.Visibility = BtoV(sessionsOpen && next == null);
        AgentNext.Visibility = BtoV(requests.Count > 1);
        AgentNext.Content = $"{requests.Position}/{requests.Count}  →";
        AgentNext.IsEnabled = agentRecording == null;
        if (next != null)
        {
            AgentTitle.Text = $"{next.Source} · {(next.Data.State == "question" ? "Вопрос" : "Запрос доступа")}";
            AgentCollapsed.Content = $"{next.Source} · ждут ответа: {requests.Count}";
        }
        else if (sessionsOpen)
        {
            AgentTitle.Text = "Agents · последние сессии";
            AgentSessions.Children.Clear();
            if (items.Length == 0) AgentSessions.Children.Add(new TextBlock { Text = "Событий пока нет. Подключения — в настройках.", TextWrapping = TextWrapping.Wrap });
            foreach (var item in items.Where(x => x.Pending == null))
            {
                AgentSessions.Children.Add(new TextBlock
                {
                    Text = $"{item.Source} · {item.Time:HH:mm} · {item.Data.State}\n{item.Data.Directory ?? item.Data.Session}\n{item.Data.Text}",
                    TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                });
            }
        }
        PositionInCorner();
    }

    private void AgentFeedback(string text)
    {
        AgentInfo.Text = text;
        AgentInfo.Visibility = BtoV(!string.IsNullOrEmpty(text));
    }

    private async void AgentMic_Click(object sender, RoutedEventArgs e)
    {
        var item = requests.Current;
        if (item == null) return;
        if (agentRecording == item) { voice.StopRecording(); return; }
        if (voice.IsBusy) { AgentFeedback("Микрофон занят."); return; }
        if (!Settings.VoiceInputEnabled) { AgentFeedback("Включите голосовой ввод в настройках."); return; }
        agentRecording = item;
        AgentNext.IsEnabled = false;
        VoiceStatusPanel.Visibility = Visibility.Collapsed;
        AgentMicIcon.Symbol = CubeKit.UI.Icons.FluentSymbol.Stop20Filled;
        await voice.StartAsync(text =>
        {
            if (item == requests.Current && !isClosed)
                AgentDraft.Text = VoiceInputController.AppendToDraft(AgentDraft.Text, text);
        });
        agentRecording = null;
        if (isClosed) return;
        AgentMicIcon.Symbol = CubeKit.UI.Icons.FluentSymbol.MicOn20;
        AgentNext.IsEnabled = true;
        if (item == requests.Current) AgentFeedback(voice.Status);
    }

    private void AgentReply_Click(object sender, RoutedEventArgs e)
    {
        var item = requests.Current;
        if (item == null) return;
        if (agentRecording != null) { AgentFeedback("Завершите запись."); return; }
        var decision = ReferenceEquals(sender, AgentDeny) ? "deny" : !ReferenceEquals(sender, AgentAllow) ? "defer" :
            item.Data.State == "question" ? "answer" : "allow";
        var text = AgentDraft.Text;
        if (decision == "answer" && string.IsNullOrWhiteSpace(text)) { AgentFeedback("Введите ответ."); return; }
        if (decision == "allow" && text.Length != 0) { AgentFeedback("Комментарий отправляется при отказе. Для разрешения очистите поле."); return; }
        AgentActions.Visibility = Visibility.Collapsed;
        if (!item.Pending.TrySetResult(new(decision, decision is "deny" or "answer" ? text : "")))
            AgentFeedback("Запрос уже закрыт.");
    }
}
