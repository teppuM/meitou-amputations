using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Network;
using Meitou.Simulation.Player;

namespace OperatingTables;

/// <summary>
/// Replicated set of characters currently lying on an Operating Table or Skeleton Operating Bed, so multiplayer clients show the "Amputate..."
/// right-click row accurately.
/// </summary>
public sealed class SurgeryView(CharacterId[] onTables)
{
    public static readonly SurgeryView Empty = new([]);
    public CharacterId[] OnTables { get; } = onTables;
}

/// <summary>
/// Registers Amputations' networked commands, snapshot extra, and replica frame sync directly on MeitouClient 0.33.0+.
/// </summary>
static class SurgeryNetwork
{
    const int MaxCharacters = 256;

    static SurgeryView? s_lastExtraRef;

    public static void Register(ModContext context)
    {
        context.RegisterCommand("surgery-order", new SurgeryOrderCodec(), AllowSurgeryOrder);
        context.RegisterCommand("lie-on-table", new LieOnTableCodec(), AllowLieOnTable);
        context.RegisterSnapshotExtra("on-tables", new SurgeryViewCodec());
        context.AddFrame(frame =>
        {
            if (SurgerySystem.Current is null) SyncFromSnapshot(frame.Snapshot);
        });
    }

    public static void SyncFromSnapshot(WorldSnapshot snapshot)
    {
        if (snapshot.Extra<SurgeryView>() is not { } extra || ReferenceEquals(extra, s_lastExtraRef)) return;
        SurgerySystem.OnTables = new HashSet<CharacterId>(extra.OnTables);
        s_lastExtraRef = extra;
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
        public void Write(BinaryWriter w, SurgeryView view)
        {
            w.Write((byte)1);
            int n = Math.Min(view.OnTables.Length, MaxCharacters);
            w.Write(n);
            for (int i = 0; i < n; i++) WriteId(w, view.OnTables[i]);
        }

        public SurgeryView Read(BinaryReader r)
        {
            _ = r.ReadByte();
            int n = Math.Clamp(r.ReadInt32(), 0, MaxCharacters);
            if (n == 0) return SurgeryView.Empty;
            var arr = new CharacterId[n];
            for (int i = 0; i < n; i++) arr[i] = ReadId(r);
            return new SurgeryView(arr);
        }
    }
}
