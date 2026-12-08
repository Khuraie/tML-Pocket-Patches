using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Hosting;

internal static class BossChecklistHostRecords
{
    internal static Action Open()
    {
        if (!ModLoader.TryGetMod("BossChecklist", out Mod mod) || mod.Version != new Version(2, 2, 4))
            return null;

        ModPlayer records = Main.LocalPlayer.GetModPlayer(mod.Find<ModPlayer>("RecordModPlayer"));
        const BindingFlags internalStatic = BindingFlags.NonPublic | BindingFlags.Static;
        object tracker = mod.Code.GetType("BossChecklist.BossChecklist", true)
            .GetField("bossTracker", internalStatic).GetValue(null);
        var keys = (List<string>)tracker.GetType().GetField("BossRecordKeys",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(tracker);
        FieldInfo field = mod.Code.GetType("BossChecklist.Systems.RecordSystem", true)
            .GetField("ServerRecordCollection", internalStatic);
        return Open(field, records, keys, Main.myPlayer);
    }

    private static Action Open(FieldInfo field, ModPlayer player, List<string> keys, int hostSlot)
    {
        // The world already loaded in singleplayer. Replaying OnWorldLoad would clear its records.
        var hostRecords = (IList)player.GetType().GetProperty("RecordsForWorld").GetValue(player);
        if (hostRecords == null)
            throw new InvalidOperationException("Boss Checklist 尚未加载房主的世界记录。");

        Type listType = field.FieldType.GetElementType();
        ConstructorInfo newRecord = listType.GetGenericArguments()[0].GetConstructor(new[] { typeof(string) });
        Array slots = Array.CreateInstance(listType, Main.maxPlayers);
        for (int slot = 0; slot < slots.Length; slot++)
        {
            if (slot == hostSlot)
            {
                // The local player receives no network copy of their personal bests.
                slots.SetValue(hostRecords, slot);
                continue;
            }
            var records = (IList)Activator.CreateInstance(listType);
            foreach (string key in keys)
                records.Add(newRecord.Invoke(new object[] { key }));
            slots.SetValue(records, slot);
        }

        object previous = field.GetValue(null);
        field.SetValue(null, slots);
        return () => field.SetValue(null, previous);
    }
}
