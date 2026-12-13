using Meitou.Modding;
using Meitou.Simulation;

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
/// Registers Amputations' networked commands and snapshot extra on MeitouClient 0.27.1+ via <see cref="MpBridge"/>. No-op on single-player builds.
/// </summary>
static class SurgeryNetwork
{
    const string ExtraKey = "operating-tables:on-tables";
    const int MaxCharacters = 256;

    static SurgeryView? s_lastExtraRef;
    static byte[]? s_lastPayload;

    public static void Register(ModContext context)
    {
        if (!MpBridge.Available) return;

        bool ok = true;
        ok &= MpBridge.TryRegisterCommand<SurgeryOrder>(context, "surgery-order", WriteSurgeryOrder, ReadSurgeryOrder, AllowSurgeryOrder);
        ok &= MpBridge.TryRegisterCommand<LieOnTable>(context, "lie-on-table", WriteLieOnTable, ReadLieOnTable, AllowLieOnTable);
        ok &= MpBridge.TryRegisterSnapshotExtra<SurgeryView>(context, "on-tables", WriteView, ReadView);
        if (ok)
        {
            MpBridge.TryRegisterSnapshotPublisher(context, "surgery-view", _ => SurgerySystem.Current?.PublishView());
            MpBridge.TryRegisterFrameSync(context, snap =>
            {
                if (SurgerySystem.Current is null) SyncFromSnapshot(snap);
            });
            context.Log("multiplayer bridge active (2 commands + on-tables view registered)");
        }
    }

    public static void SyncFromSnapshot(WorldSnapshot snapshot)
    {
        if (MpBridge.ReadSnapshotExtra<SurgeryView>(snapshot) is { } extra)
        {
            if (ReferenceEquals(extra, s_lastExtraRef)) return;
            SurgerySystem.OnTables = new HashSet<CharacterId>(extra.OnTables);
            s_lastExtraRef = extra;
            return;
        }
        var payload = MpBridge.FindModExtraPayload(snapshot, ExtraKey);
        if (payload is null || ReferenceEquals(payload, s_lastPayload)) return;
        try
        {
            using var ms = new MemoryStream(payload, writable: false);
            using var br = new BinaryReader(ms);
            var view = ReadView(br);
            SurgerySystem.OnTables = new HashSet<CharacterId>(view.OnTables);
            s_lastPayload = payload;
        }
        catch
        {
            // Ignore malformed payload
        }
    }

    static bool AllowSurgeryOrder(World world, SurgeryOrder order)
    {
        if (MpBridge.TrySeatOf(world, order) is not { } seat) return false;
        if (!MpBridge.MayControlCharacter(world, seat, order.Surgeon)) return false;
        if (!world.Characters.TryResolveNext(order.Patient, out int p)) return false;
        return world.Characters.Cold(p)?.Faction == seat.FactionIndex;
    }

    static bool AllowLieOnTable(World world, LieOnTable lie)
    {
        if (lie.Characters.Count == 0 || lie.Characters.Count > MaxCharacters) return false;
        if (MpBridge.TrySeatOf(world, lie) is not { } seat) return false;
        foreach (var id in lie.Characters)
            if (MpBridge.MayControlCharacter(world, seat, id)) return true;
        return false;
    }

    static void WriteId(BinaryWriter w, CharacterId id)
    {
        w.Write(id.Slot);
        w.Write(id.Generation);
    }

    static CharacterId ReadId(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32());

    static void WriteSurgeryOrder(BinaryWriter w, SurgeryOrder cmd)
    {
        WriteId(w, cmd.Surgeon);
        WriteId(w, cmd.Patient);
        w.Write(cmd.Limbs);
        w.Write(cmd.Queued);
    }

    static SurgeryOrder ReadSurgeryOrder(BinaryReader r, long tick) =>
        new(ReadId(r), ReadId(r))
        {
            Tick = tick,
            Limbs = r.ReadInt32(),
            Queued = r.ReadBoolean(),
        };

    static void WriteLieOnTable(BinaryWriter w, LieOnTable cmd)
    {
        int n = Math.Min(cmd.Characters.Count, MaxCharacters);
        w.Write(n);
        for (int i = 0; i < n; i++) WriteId(w, cmd.Characters[i]);
    }

    static LieOnTable ReadLieOnTable(BinaryReader r, long tick)
    {
        int n = Math.Clamp(r.ReadInt32(), 0, MaxCharacters);
        var list = new CharacterId[n];
        for (int i = 0; i < n; i++) list[i] = ReadId(r);
        return new LieOnTable(list) { Tick = tick };
    }

    static void WriteView(BinaryWriter w, SurgeryView view)
    {
        w.Write((byte)1);
        int n = Math.Min(view.OnTables.Length, MaxCharacters);
        w.Write(n);
        for (int i = 0; i < n; i++) WriteId(w, view.OnTables[i]);
    }

    static SurgeryView ReadView(BinaryReader r)
    {
        _ = r.ReadByte();
        int n = Math.Clamp(r.ReadInt32(), 0, MaxCharacters);
        if (n == 0) return SurgeryView.Empty;
        var arr = new CharacterId[n];
        for (int i = 0; i < n; i++) arr[i] = ReadId(r);
        return new SurgeryView(arr);
    }
}
