// SPDX-License-Identifier: MIT

using Content.Shared.Administration.Logs;
using Content.Shared.Database;
using Content.Shared.Ghost;
using Content.Shared.Mind.Components;
using Content.Shared.Teleportation.Components; // Arcane
using Content.Shared.Teleportation.Systems;
using Robust.Shared.Map;

namespace Content.Server.Teleportation;

public sealed class PortalSystem : SharedPortalSystem
{
    [Dependency] private readonly ISharedAdminLogManager _adminLogger = default!;

    // Arcane-Edit-Start
    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PortalComponent, ComponentRemove>(OnPortalRemove);
    }

    private void OnPortalRemove(EntityUid portal, PortalComponent component, ComponentRemove args)
    {
        var timeouts = AllEntityQuery<PortalTimeoutComponent>();
        while (timeouts.MoveNext(out var uid, out var timeout))
        {
            if (TerminatingOrDeleted(uid))
                continue;

            if (timeout.ExitPortal == portal)
            {
                RemCompDeferred<PortalTimeoutComponent>(uid);
                continue;
            }

            if (timeout.EnteredPortal != portal)
                continue;

            // Closing the entrance does not release a traveler still on the exit.
            timeout.EnteredPortal = null;
            Dirty(uid, timeout);
        }
    }
    // Arcane-Edit-End

    // TODO Move to shared
    protected override void LogTeleport(EntityUid portal, EntityUid subject, EntityCoordinates source,
        EntityCoordinates target)
    {
        if (HasComp<MindContainerComponent>(subject) && !HasComp<GhostComponent>(subject))
            _adminLogger.Add(LogType.Teleport, LogImpact.Low, $"{ToPrettyString(subject):player} teleported via {ToPrettyString(portal)} from {source} to {target}");
    }
}