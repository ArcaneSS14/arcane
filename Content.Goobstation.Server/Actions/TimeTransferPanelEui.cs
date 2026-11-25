// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Goobstation.Shared.Administration;
using Content.Server.Administration;
using Content.Server.Administration.Commands;
using Content.Server.Administration.Managers;
using Content.Server.Database;
using Content.Server.EUI;
using Content.Shared.Administration;
using Content.Shared.Eui;
using Robust.Shared.Network;
// Arcane-Start
using Content.Server.Players.PlayTimeTracking;
using System.Threading.Tasks;
// Arcane-End

namespace Content.Goobstation.Server.Actions;

public sealed partial class TimeTransferPanelEui : BaseEui
{
    [Dependency] private IAdminManager _adminMan = default!;
    [Dependency] private ILogManager _log = default!;
    [Dependency] private IPlayerLocator _playerLocator = default!;
    [Dependency] private PlayTimeTrackingManager _playTimeTracking = default!; // Arcane-Edit: DB writer > queued playtime writer

    private readonly ISawmill _sawmill;

    public TimeTransferPanelEui()
    {
        IoCManager.InjectDependencies(this);

        _sawmill = _log.GetSawmill("admin.time_eui");
    }

    public override TimeTransferPanelEuiState GetNewState()
    {
        var hasFlag = _adminMan.HasAdminFlag(Player, AdminFlags.Host); // Arcane

        return new TimeTransferPanelEuiState(hasFlag);
    }

    public override void HandleMessage(EuiMessageBase msg)
    {
        base.HandleMessage(msg);

        if (msg is not TimeTransferEuiMessage message)
            return;

        TransferTime(message.PlayerId, message.TimeData, message.Overwrite);
    }

    // Arcane-Edit-Start
    public async void TransferTime(string playerId, List<TimeTransferData> timeData, bool overwrite)
    {
        try
        {
            if (!_adminMan.HasAdminFlag(Player, AdminFlags.Host))
            {
                _sawmill.Warning($"{Player.Name} ({Player.UserId} tried to modify roles time without host flag)");
                return;
            }

            var playerData = await _playerLocator.LookupIdByNameAsync(playerId);
            if (playerData == null)
            {
                _sawmill.Warning($"{Player.Name} ({Player.UserId} tried to add roles time to not existing player {playerId})");
                SendMessage(new TimeTransferWarningEuiMessage(Loc.GetString("time-transfer-panel-no-player-database-message"), Color.Red));
                return;
            }

            if (overwrite)
                await SetTime(playerData.UserId, timeData);
            else
                await AddTime(playerData.UserId, timeData);
        }
        catch (Exception exception)
        {
            _sawmill.Error(exception.ToString());
            SendMessage(new TimeTransferWarningEuiMessage(Loc.GetString("cmd-playtime-save-failed"), Color.Red));
        }
    }

    public Task SetTime(NetUserId userId, List<TimeTransferData> timeData)
    {
        return ChangeTime(userId, timeData, overwrite: true);
    }

    public Task AddTime(NetUserId userId, List<TimeTransferData> timeData)
    {
        return ChangeTime(userId, timeData, overwrite: false);
    }

    private async Task ChangeTime(NetUserId userId, List<TimeTransferData> timeData, bool overwrite)
    {
        // Recheck after the asynchronous player lookup, including calls through the public methods.
        if (!_adminMan.HasAdminFlag(Player, AdminFlags.Host))
        {
            _sawmill.Warning($"{Player.Name} ({Player.UserId} tried to modify roles time without host flag)");
            return;
        }

        var updates = new List<PlayTimeUpdate>();
        foreach (var data in timeData)
        {
            var time = TimeSpan.FromMinutes(PlayTimeCommandUtilities.CountMinutes(data.TimeString));
            updates.Add(new PlayTimeUpdate(userId, data.PlaytimeTracker, time));
        }

        await _playTimeTracking.AdjustPlayTimes(updates, overwrite);
        _sawmill.Info($"{Player.Name} ({Player.UserId} saved {updates.Count} trackers for {userId})");
        var key = overwrite ? "time-transfer-panel-warning-set-success" : "time-transfer-panel-warning-add-success";
        SendMessage(new TimeTransferWarningEuiMessage(Loc.GetString(key), Color.LightGreen));
    }
    // Arcane-Edit-End

    public override async void Opened()
    {
        base.Opened();
        _adminMan.OnPermsChanged += OnPermsChanged;
    }

    public override void Closed()
    {
        base.Closed();
        _adminMan.OnPermsChanged -= OnPermsChanged;
    }

    private void OnPermsChanged(AdminPermsChangedEventArgs args)
    {
        if (args.Player != Player)
        {
            return;
        }

        StateDirty();
    }
}
