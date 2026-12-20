// SPDX-License-Identifier: AGPL-3.0-or-later

using Content.Server.Medical.Components;
using Content.Shared._Arcane.Genetics.Console;
using Content.Shared._Arcane.Medical;
using Content.Shared.DeviceLinking;
using Content.Shared.DeviceLinking.Events;
using Robust.Shared.Containers;

namespace Content.Server._Arcane.Genetics.Console;

/// <summary>
/// Publish the current occupant both for saved links and for links made during a round.
/// The medical scanner's ConnectedConsole remains owned by cloning.
/// </summary>
public sealed partial class GeneticsScannerLinkSystem : EntitySystem
{
    [Dependency] private readonly SharedDeviceLinkSystem _links = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<GeneticsScannerComponent, MapInitEvent>(OnMapInit);
        SubscribeLocalEvent<GeneticsConsoleComponent, NewLinkEvent>(OnLinked);
        SubscribeLocalEvent<GeneticsConsoleComponent, PortDisconnectedEvent>(OnDisconnected);
        SubscribeLocalEvent<GeneticsConsoleComponent, AnchorStateChangedEvent>(OnConsoleAnchor);
        SubscribeLocalEvent<MedicalScannerComponent, EntInsertedIntoContainerMessage>(OnInserted);
        SubscribeLocalEvent<MedicalScannerComponent, EntRemovedFromContainerMessage>(OnRemoved);
        SubscribeLocalEvent<GeneticsScannerLinkComponent, AnchorStateChangedEvent>(OnScannerAnchor);
    }

    private void OnMapInit(Entity<GeneticsScannerComponent> ent, ref MapInitEvent args)
    {
        if (HasComp<GeneticsConsoleComponent>(ent))
            RefreshLinks(ent);
    }

    private void OnConsoleAnchor(Entity<GeneticsConsoleComponent> ent, ref AnchorStateChangedEvent args)
    {
        RefreshLinks(ent);
    }

    private void RefreshLinks(EntityUid console)
    {
        foreach (var scanner in _links.GetLinkedSinks(console, "MedicalScannerSender"))
            Refresh(console, scanner);
    }

    private void OnLinked(Entity<GeneticsConsoleComponent> ent, ref NewLinkEvent args)
    {
        Refresh(ent, args.Sink);
    }

    private void OnDisconnected(Entity<GeneticsConsoleComponent> ent, ref PortDisconnectedEvent args)
    {
        var ev = new ScannerDisconnectedEvent(args.RemovedPortUid);
        RaiseLocalEvent(ent, ref ev);
    }

    private void OnScannerAnchor(Entity<GeneticsScannerLinkComponent> ent, ref AnchorStateChangedEvent args)
    {
        if (!TryComp<DeviceLinkSinkComponent>(ent, out var sink))
            return;

        foreach (var source in sink.LinkedSources)
        {
            if (HasComp<GeneticsConsoleComponent>(source))
                Refresh(source, ent);
        }
    }

    private void Refresh(EntityUid console, EntityUid scanner)
    {
        if (!TryComp<MedicalScannerComponent>(scanner, out var comp))
            return;

        EnsureComp<GeneticsScannerLinkComponent>(scanner);
        if (!Transform(console).Anchored || !Transform(scanner).Anchored)
        {
            var disconnected = new ScannerDisconnectedEvent(scanner);
            RaiseLocalEvent(console, ref disconnected);
            return;
        }

        var connected = new ScannerConnectedEvent(scanner);
        RaiseLocalEvent(console, ref connected);
        if (comp.BodyContainer.ContainedEntity is { } mob)
        {
            var inserted = new ScannerInsertedEvent(scanner, mob);
            RaiseLocalEvent(console, ref inserted);
        }
    }

    private void OnInserted(Entity<MedicalScannerComponent> ent, ref EntInsertedIntoContainerMessage args)
    {
        if (args.Container != ent.Comp.BodyContainer || !TryComp<DeviceLinkSinkComponent>(ent, out var sink))
            return;

        var ev = new ScannerInsertedEvent(ent, args.Entity);
        foreach (var source in sink.LinkedSources)
            RaiseLocalEvent(source, ref ev);
    }

    private void OnRemoved(Entity<MedicalScannerComponent> ent, ref EntRemovedFromContainerMessage args)
    {
        if (args.Container != ent.Comp.BodyContainer || !TryComp<DeviceLinkSinkComponent>(ent, out var sink))
            return;

        var ev = new ScannerEjectedEvent(ent, args.Entity);
        foreach (var source in sink.LinkedSources)
            RaiseLocalEvent(source, ref ev);
    }
}

[RegisterComponent]
public sealed partial class GeneticsScannerLinkComponent : Component;
