// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Utility;
using Robust.Shared.Serialization;
using Content.Shared.Database;
using Content.Shared.DoAfter;
using Content.Shared.UserInterface;
using Content.Shared._Arcane.Medical;
using Content.Shared._Arcane.Genetics.Mutations;

namespace Content.Shared._Arcane.Genetics.Console;

public sealed partial class GeneticsConsoleSystem
{
    private List<SequenceState> _sequences = new();

    [Dependency] private EntityQuery<GeneticsScannerComponent> _scannerQuery = default!;

    private void InitializeScanner()
    {
        SubscribeLocalEvent<GeneticsScannerComponent, ScannerConnectedEvent>(OnScannerConnected);
        SubscribeLocalEvent<GeneticsScannerComponent, ScannerDisconnectedEvent>(OnScannerDisconnected);
        SubscribeLocalEvent<GeneticsScannerComponent, ScannerInsertedEvent>(OnScannerInserted);
        SubscribeLocalEvent<GeneticsScannerComponent, ScannerEjectedEvent>(OnScannerEjected);
        SubscribeLocalEvent<GeneticsScannerComponent, ScanDoAfterEvent>(OnScanDoAfter);
        SubscribeLocalEvent<GeneticsScannerComponent, DoAfterAttemptEvent<ScanDoAfterEvent>>(OnScanCheck);
        SubscribeLocalEvent<GeneticsScannerComponent, AfterActivatableUIOpenEvent>(OnUIOpened);
        Subs.BuiEvents<GeneticsScannerComponent>(GeneticsConsoleUiKey.Key, subs =>
        {
            subs.Event<GeneticsConsoleScanMessage>(OnScan);
        });
    }

    #region Event Handlers

    private void OnScannerConnected(Entity<GeneticsScannerComponent> ent, ref ScannerConnectedEvent args)
    {
        SetScanner(ent.AsNullable(), args.Scanner);
    }

    private void OnScannerDisconnected(Entity<GeneticsScannerComponent> ent, ref ScannerDisconnectedEvent args)
    {
        // Arcane-Start
        if (ent.Comp.Scanner != args.Scanner)
            return;
        // Arcane-End

        SetScanner(ent.AsNullable(), null);
    }

    private void OnScannerInserted(Entity<GeneticsScannerComponent> ent, ref ScannerInsertedEvent args)
    {
        // Arcane-Start
        if (ent.Comp.Scanner != args.Scanner)
            return;
        // Arcane-End

        SetScannedMob(ent.AsNullable(), args.Target);
    }

    private void OnScannerEjected(Entity<GeneticsScannerComponent> ent, ref ScannerEjectedEvent args)
    {
        // Arcane-Start
        if (ent.Comp.Scanner != args.Scanner || ent.Comp.ScannedMob != args.Target)
            return;
        // Arcane-End

        SetScannedMob(ent.AsNullable(), null);
    }

    private void OnScan(Entity<GeneticsScannerComponent> ent, ref GeneticsConsoleScanMessage args)
    {
        if (ent.Comp.ScannedMob is not {} mob)
            return;

        if (!CanScan(ent.AsNullable(), mob))
            return;

        var doAfterArgs = new DoAfterArgs(
            EntityManager,
            args.Actor,
            ent.Comp.ScanDelay,
            new ScanDoAfterEvent(GetNetEntity(mob)),
            eventTarget: ent,
            // The console operator cannot directly reach a patient inside the medical scanner.
            target: ent.Comp.Scanner == ent.Owner ? mob : ent.Owner,
            used: ent)
        {
            BreakOnMove = true,
            BreakOnDamage = true,
            AttemptFrequency = AttemptFrequency.EveryTick
        };
        // Arcane-Edit-Start: announce scanning only while the action is still running
        if (SetBusy(ent.AsNullable(), doAfterArgs))
            Speak(ent, "scanning");
        // Arcane-Edit-End
    }

    private void OnScanDoAfter(Entity<GeneticsScannerComponent> ent, ref ScanDoAfterEvent args)
    {
        SetBusy(ent.AsNullable(), false);
        if (args.Cancelled)
        {
            Speak(ent, "scan-failed");
            return;
        }

        args.Handled = true;
        var mob = GetEntity(args.Mob);
        if (!CanScan(ent.AsNullable(), mob))
        {
            Speak(ent, "scan-failed");
            return;
        }

        var damage = _mutation.GetGeneticDamage(mob) ?? 0;
        if (damage > ent.Comp.MaxGeneticDamage)
        {
            Speak(ent, "genetic-damage");
            return;
        }

        _adminLog.Add(LogType.Genetics, LogImpact.Low, $"{mob:target} was scanned by {args.User:user} with console {ent.Owner:console}");
        _audio.PlayPredicted(ent.Comp.ScanSound, ent, args.User);

        Speak(ent, "scanned");
        if (_net.IsServer)
            _genome.ScanGenome(mob);
        UpdateUI(ent.AsNullable());
    }

    private void OnScanCheck(Entity<GeneticsScannerComponent> ent, ref DoAfterAttemptEvent<ScanDoAfterEvent> args)
    {
        var mob = GetEntity(args.Event.Mob);
        if (!CanKeepWorkingOn(ent.AsNullable(), mob))
            args.Cancel();
    }

    private void OnUIOpened(Entity<GeneticsScannerComponent> ent, ref AfterActivatableUIOpenEvent args)
    {
        UpdateUI(ent.AsNullable());
    }

    #endregion

    private void SetScanner(Entity<GeneticsScannerComponent?> ent, EntityUid? scanner)
    {
        if (!_scannerQuery.Resolve(ent, ref ent.Comp, false) || ent.Comp.Scanner == scanner)
            return;

        ent.Comp.Scanner = scanner;
        DirtyField(ent, nameof(GeneticsScannerComponent.Scanner));
        // Arcane-Edit-Start
        if (ent.Comp.ScannedMob != null)
            SetScannedMob(ent, null);
        else
            UpdateUI(ent);
        // Arcane-Edit-End
    }

    private void SetScannedMob(Entity<GeneticsScannerComponent?> ent, EntityUid? mob)
    {
        if (TerminatingOrDeleted(ent) ||
            !_scannerQuery.Resolve(ent, ref ent.Comp) ||
            ent.Comp.ScannedMob == mob)
            return;

        ent.Comp.ScannedMob = mob;
        DirtyField(ent, nameof(GeneticsScannerComponent.ScannedMob));
        UpdateUI(ent);
    }

    private void SetBusy(Entity<GeneticsScannerComponent?> ent, bool busy)
    {
        if (!_scannerQuery.Resolve(ent, ref ent.Comp) || ent.Comp.Busy == busy)
            return;

        ent.Comp.Busy = busy;
        DirtyField(ent, nameof(GeneticsScannerComponent.Busy));
    }

    private bool SetBusy(Entity<GeneticsScannerComponent?> ent, DoAfterArgs args) // Arcane-Edit: void > return whether the action is running
    {
        // set it first incase an aghost is using it so it doesn't get stuck as true, the event handler would run before the SetBusy otherwise
        SetBusy(ent, true);
        if (!_doAfter.TryStartDoAfter(args))
            SetBusy(ent, false);

        return _scannerQuery.TryComp(ent.Owner, out var scanner) && scanner.Busy; // Arcane
    }

    private void UpdateUI(Entity<GeneticsScannerComponent?> ent)
    {
        if (!_net.IsServer || !_scannerQuery.Resolve(ent, ref ent.Comp)) // Arcane-Edit: resolve scanner > publish genome state only on the server
            return;

        _sequences.Clear();
        if (ent.Comp.ScannedMob is {} mob)
            _genome.AddSequenceStates(mob, _sequences);
        var state = new GeneticsConsoleState([.._sequences]); // Arcane-Edit: shared buffer > independent list per published state
        _ui.SetUiState(ent.Owner, GeneticsConsoleUiKey.Key, state);
    }

    #region Public API

    public bool CanWorkOn(Entity<GeneticsScannerComponent?> ent, EntityUid mob)
        => _scannerQuery.Resolve(ent, ref ent.Comp) &&
            !ent.Comp.Busy &&
            CanKeepWorkingOn(ent, mob);

    public bool CanKeepWorkingOn(Entity<GeneticsScannerComponent?> ent, EntityUid mob)
        => _scannerQuery.Resolve(ent, ref ent.Comp) &&
            ent.Comp.Scanner != null && // Arcane
            ent.Comp.ScannedMob == mob && // no bait n switch
            _mutation.CanMutate(mob) &&
            _power.IsPowered(ent.Owner);

    public bool CanScan(Entity<GeneticsScannerComponent?> ent, EntityUid mob)
        => CanWorkOn(ent, mob)
            && !_genome.IsScanned(mob); // can't scan someone multiple times

    /// <summary>
    /// Returns a mob if one is in the scanner.
    /// </summary>
    public EntityUid? GetScannedMob(Entity<GeneticsScannerComponent?> ent)
        => _scannerQuery.Resolve(ent, ref ent.Comp) && ent.Comp.ScannedMob is {} mob
            ? mob
            : null;

    /// <summary>
    /// Returns a mob if one is in the scanner and it can be worked on.
    /// </summary>
    public EntityUid? GetWorkableMob(Entity<GeneticsScannerComponent?> ent)
        => GetScannedMob(ent) is {} mob && CanWorkOn(ent, mob)
            ? mob
            : null;

    #endregion
}

[Serializable, NetSerializable]
public sealed partial class ScanDoAfterEvent : DoAfterEvent
{
    public NetEntity Mob;

    public ScanDoAfterEvent(NetEntity mob)
    {
        Mob = mob;
    }

    public override DoAfterEvent Clone()
        => new ScanDoAfterEvent(Mob);
}
