using System.Linq;
using Content.Client.Administration.UI;
using Content.Client.Administration.UI.CustomControls;
using Content.Client.Administration.UI.Logs;
using Content.Client.UserInterface.Controls;
using Content.Client.UserInterface.Systems.MenuBar.Widgets;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server.Administration.Commands;
using Content.Server.Administration.Logs;
using Content.Shared.Database;

namespace Content.IntegrationTests.Tests.Administration.Logs;

public sealed class LogWindowTest : InteractionTest
{
    protected override PoolSettings Settings => new() { Connected = true, Dirty = true, AdminLogsEnabled = true, DummyTicker = false };

    [Test]
    public async Task TestAdminLogsWindow()
    {
        // First, generate a new log
        var log = Server.Resolve<IAdminLogManager>();
        var guid = Guid.NewGuid();
        await Server.WaitPost(() => log.Add(LogType.Unknown, $"{SPlayer} test log 1: {guid}"));
        await WaitForLog(log, guid);

        // Click the admin button in the menu bar
        await ClickWidgetControl<GameTopMenuBar, MenuButton>(nameof(GameTopMenuBar.AdminButton));
        var adminWindow = GetWindow<AdminMenuWindow>();

        // Find and click the "open logs" button.
        Assert.That(TryGetControlFromChildren<CommandButton>(x => x.Command == OpenAdminLogsCommand.Cmd, adminWindow, out var btn));
        await ClickControl(btn!);
        var logWindow = GetWindow<AdminLogsWindow>();

        // Find the log search field and refresh buttons
        var search = logWindow.Logs.LogSearch;
        var refresh = logWindow.Logs.RefreshButton;
        var cont = logWindow.Logs.LogsContainer;

        // Arcane-Edit-Start
        // The first window state starts an automatic request. Do not refresh while it is still running.
        await WaitForCondition(
            () => logWindow.Logs.SelectedRoundId > 0 &&
                  logWindow.Logs.SelectedPlayers.Contains(ServerSession.UserId.UserId) &&
                  cont.Children.OfType<AdminLogLabel>().Any(label => label.Log.Message.Contains(guid.ToString())),
            "the initial admin logs response");
        // Arcane-Edit-End

        // Search for the log we added earlier.
        await Client.WaitPost(() => search.Text = guid.ToString());
        await ClickControl(refresh);
        // Arcane-Edit-Start
        AdminLogLabel[] searchResult = [];
        await WaitForCondition(() =>
        {
            searchResult = cont.Children.Where(x => x.Visible && x is AdminLogLabel).Cast<AdminLogLabel>().ToArray();
            return searchResult.Length == 1 && searchResult[0].Log.Message.Contains(guid.ToString());
        }, "the first admin log search result");
        // Arcane-Edit-End
        Assert.That(searchResult, Has.Length.EqualTo(1));
        Assert.That(searchResult[0].Log.Message, Contains.Substring($" test log 1: {guid}"));

        // Add a new log
        guid = Guid.NewGuid();
        await Server.WaitPost(() => log.Add(LogType.Unknown, $"{SPlayer} test log 2: {guid}"));
        await WaitForLog(log, guid);

        // Update the search and refresh
        await Client.WaitPost(() => search.Text = guid.ToString());
        await ClickControl(refresh);
        // Arcane-Edit-Start
        await WaitForCondition(() =>
        {
            searchResult = cont.Children.Where(x => x.Visible && x is AdminLogLabel).Cast<AdminLogLabel>().ToArray();
            return searchResult.Length == 1 && searchResult[0].Log.Message.Contains(guid.ToString());
        }, "the second admin log search result");
        // Arcane-Edit-End
        Assert.That(searchResult, Has.Length.EqualTo(1));
        Assert.That(searchResult[0].Log.Message, Contains.Substring($" test log 2: {guid}"));
    }

    // Arcane-Edit-Start
    private Task WaitForLog(IAdminLogManager log, Guid guid)
    {
        return PoolManager.WaitUntil(Server, async () =>
        {
            var logs = await log.CurrentRoundLogs(new LogFilter { Search = guid.ToString() });
            return logs.Count == 1;
        });
    }

    private async Task WaitForCondition(Func<bool> condition, string description, int maxTicks = 600)
    {
        for (var i = 0; i < maxTicks; i++)
        {
            if (condition())
                return;

            await RunTicks(1);
        }

        Assert.Fail($"Timed out waiting for {description} after {maxTicks} ticks.");
    }
    // Arcane-Edit-End
}
