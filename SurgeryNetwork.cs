using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Network;
using Meitou.Simulation.Player;

namespace OperatingTables;

/// <summary>
/// One living player character currently lying on an Operating Table or Skeleton Operating Bed, paired with that table's building id so both
/// character and table right-click menus can offer "Amputate...".
/// </summary>
public readonly record struct TableOccupant(CharacterId Patient, string BuildingId);

/// <summary>
/// Replicated list of characters currently lying on an Operating Table or Skeleton Operating Bed, so both single-player and multiplayer clients
/// show the "Amputate..." right-click row accurately.
/// </summary>
public sealed class SurgeryView(TableOccupant[] occupants)
{
    public static readonly SurgeryView Empty = new([]);
    public TableOccupant[] Occupants { get; } = occupants;
}

/// <summary>
/// Snapshot-side patient details read by <see cref="SurgeryMenu"/> when building a character or table right-click menu.
/// </summary>
internal sealed record PatientInfo(CharacterId Id, string Name, int LimbBits, int Faction, string BuildingId);

/// <summary>
/// Immutable per-frame menu lookup built from <see cref="WorldSnapshot"/> for <see cref="SurgeryMenu"/>.
/// </summary>
internal sealed record MenuState(
    int ViewerFaction,
    IReadOnlyDictionary<CharacterId, PatientInfo> ByPatient,
    IReadOnlyDictionary<string, PatientInfo> ByBuilding)
{
    public static readonly MenuState Empty = new(
        -1,
        new Dictionary<CharacterId, PatientInfo>(),
        new Dictionary<string, PatientInfo>(StringComparer.Ordinal));
}

/// <summary>
/// Registers Amputations' networked commands, snapshot extra, and per-frame snapshot sync directly on MeitouClient 0.33.0+.
/// </summary>
static class SurgeryNetwork
{
    const int MaxCharacters = 256;
    static readonly HashSet<CharacterId> EmptySet = [];

    static SurgeryView? s_lastExtraRef;
    static long s_lastTick = -1;
    static int s_lastViewerFaction = -2;

    public static volatile MenuState State = MenuState.Empty;

    public static void Register(ModContext context)
    {
        context.RegisterCommand("surgery-order", new SurgeryOrderCodec(), AllowSurgeryOrder);
        context.RegisterCommand("lie-on-table", new LieOnTableCodec(), AllowLieOnTable);
        context.RegisterSnapshotExtra("on-tables", new SurgeryViewCodec());
        context.AddFrame(frame => SyncFromSnapshot(frame.Snapshot));
    }

    public static void SyncFromSnapshot(WorldSnapshot snapshot)
    {
        var extra = snapshot.Extra<SurgeryView>();
        int viewerFaction = snapshot.Viewer.Faction;
        if (extra is null || extra.Occupants.Length == 0)
        {
            if (!ReferenceEquals(State, MenuState.Empty))
            {
                State = MenuState.Empty;
                SurgerySystem.OnTables = EmptySet;
            }
            s_lastExtraRef = extra;
            s_lastTick = -1;
            s_lastViewerFaction = -2;
            return;
        }

        if (ReferenceEquals(extra, s_lastExtraRef) && snapshot.Tick == s_lastTick && viewerFaction == s_lastViewerFaction)
            return;

        var wanted = new Dictionary<CharacterId, string>(extra.Occupants.Length);
        foreach (var occ in extra.Occupants)
            wanted[occ.Patient] = occ.BuildingId;

        var byPatient = new Dictionary<CharacterId, PatientInfo>(wanted.Count);
        var byBuilding = new Dictionary<string, PatientInfo>(wanted.Count, StringComparer.Ordinal);
        var onTables = new HashSet<CharacterId>(wanted.Count);

        foreach (var ch in snapshot.Characters)
        {
            if (!wanted.TryGetValue(ch.Id, out var buildingId)) continue;
            if (!ch.InBed || ch.Body is { Dead: true }) continue;
            var info = new PatientInfo(ch.Id, ch.Name, ch.LimbBits, ch.Faction, buildingId);
            byPatient[ch.Id] = info;
            onTables.Add(ch.Id);
            if (!string.IsNullOrEmpty(buildingId))
                byBuilding[buildingId] = info;
        }

        State = byPatient.Count == 0 ? MenuState.Empty : new MenuState(viewerFaction, byPatient, byBuilding);
        SurgerySystem.OnTables = onTables;
        s_lastExtraRef = extra;
        s_lastTick = snapshot.Tick;
        s_lastViewerFaction = viewerFaction;
    }

    public static bool IsHumanFaction(World world, int factionIndex) =>
        factionIndex >= 0 && world.Players.Of(factionIndex) is { Exists: true };

    public static PlayerSeat? TrySeatOf(World world, SimCommand command) =>
        world.Players.SeatOf(command);

    public static bool MayControlCharacter(World world, PlayerSeat seat, CharacterId id)
    {
        if (!world.Characters.TryResolveNext(id, out int slot)) return false;
        if (world.Characters.Cold(slot) is not { } cold) return false;
        if (cold.Faction != seat.Faction.Index) return false;
        return seat.Id == 0 || seat.Faction.Roles.MayControl(cold.SquadId, seat.MemberKey);
    }

    static bool AllowSurgeryOrder(World world, SurgeryOrder order)
    {
        if (TrySeatOf(world, order) is not { } seat) return false;
        if (!MayControlCharacter(world, seat, order.Surgeon)) return false;
        if (!world.Characters.TryResolveNext(order.Patient, out int p)) return false;
        return world.Characters.Cold(p)?.Faction == seat.Faction.Index;
    }

    static bool AllowLieOnTable(World world, LieOnTable lie)
    {
        if (lie.Characters.Count == 0 || lie.Characters.Count > MaxCharacters) return false;
        if (TrySeatOf(world, lie) is not { } seat) return false;
        foreach (var id in lie.Characters)
            if (MayControlCharacter(world, seat, id)) return true;
        return false;
    }

    static void WriteId(BinaryWriter w, CharacterId id)
    {
        w.Write(id.Slot);
        w.Write(id.Generation);
    }

    static CharacterId ReadId(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32());

    sealed class SurgeryOrderCodec : ICommandCodec<SurgeryOrder>
    {
        public void Write(BinaryWriter w, SurgeryOrder cmd)
        {
            WriteId(w, cmd.Surgeon);
            WriteId(w, cmd.Patient);
            w.Write(cmd.Limbs);
            w.Write(cmd.Queued);
        }

        public SurgeryOrder Read(BinaryReader r, long tick) =>
            new(ReadId(r), ReadId(r))
            {
                Tick = tick,
                Limbs = r.ReadInt32(),
                Queued = r.ReadBoolean(),
            };
    }

    sealed class LieOnTableCodec : ICommandCodec<LieOnTable>
    {
        public void Write(BinaryWriter w, LieOnTable cmd)
        {
            int n = Math.Min(cmd.Characters.Count, MaxCharacters);
            w.Write(n);
            for (int i = 0; i < n; i++) WriteId(w, cmd.Characters[i]);
        }

        public LieOnTable Read(BinaryReader r, long tick)
        {
            int n = Math.Clamp(r.ReadInt32(), 0, MaxCharacters);
            var list = new CharacterId[n];
            for (int i = 0; i < n; i++) list[i] = ReadId(r);
            return new LieOnTable(list) { Tick = tick };
        }
    }

    sealed class SurgeryViewCodec : ISnapshotExtraCodec<SurgeryView>
    {
        const byte FormatVersion = 2;

        public void Write(BinaryWriter w, SurgeryView view)
        {
            w.Write(FormatVersion);
            int n = Math.Min(view.Occupants.Length, MaxCharacters);
            w.Write(n);
            for (int i = 0; i < n; i++)
            {
                WriteId(w, view.Occupants[i].Patient);
                w.Write(view.Occupants[i].BuildingId);
            }
        }

        public SurgeryView Read(BinaryReader r)
        {
            byte version = r.ReadByte();
            int n = Math.Clamp(r.ReadInt32(), 0, MaxCharacters);
            if (n == 0) return SurgeryView.Empty;

            if (version == 1)
            {
                var arr = new TableOccupant[n];
                for (int i = 0; i < n; i++) arr[i] = new TableOccupant(ReadId(r), "");
                return new SurgeryView(arr);
            }

            if (version == FormatVersion)
            {
                var arr = new TableOccupant[n];
                for (int i = 0; i < n; i++) arr[i] = new TableOccupant(ReadId(r), r.ReadString());
                return new SurgeryView(arr);
            }

            return SurgeryView.Empty;
        }
    }
}
