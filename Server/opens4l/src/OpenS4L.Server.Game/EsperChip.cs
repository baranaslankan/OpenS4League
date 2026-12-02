using System;
using System.Collections.Generic;
using System.Linq;
using OpenS4L.Server.Game.Services;

namespace OpenS4L.Server.Game
{
    /// <summary>
    /// Item_UseEsperChip_Req: puts an esper chip's effect into an item. Chip effects are the only
    /// item effects of the 2xxxxxxxxx family (2102304002 weapon chips, 2299605001 "pet SP recovery
    /// +1%"); an item holds one, a new chip replaces it. The chip is used up.
    /// </summary>
    public static class EsperChip
    {
        public const uint ChipEffectMin = 2000000000;

        public static bool IsChipEffect(uint effect) => effect >= ChipEffectMin;

        /// <summary>
        /// Whether the chip fits the item (item.x7 &lt;esperchip&gt;): the category always; the sub
        /// category for costumes and for weapon chips of one weapon type (a weapon chip without a
        /// weapon type fits every weapon).
        /// </summary>
        public static bool Fits(PlayerItem target, PlayerItem chip, GameDataService gameData)
        {
            if (chip.ItemNumber.Category != ItemCategory.EsperChip)
                return false;

            var info = gameData.Items.GetValueOrDefault(chip.ItemNumber);
            if (info == null || info.EsperChipCategory == 0)
                return false;

            if ((int)target.ItemNumber.Category != info.EsperChipCategory)
                return false;

            if (target.ItemNumber.Category == ItemCategory.Costume || info.EsperChipWeaponType > 0)
                return target.ItemNumber.SubCategory == info.EsperChipSubCategory;

            return true;
        }

        /// <summary>Puts the chip into the item; returns the effect given, or null when it can't.</summary>
        public static uint? Insert(Player plr, PlayerItem target, PlayerItem chip, GameDataService gameData, Random random)
        {
            if (target == null || chip == null || target.Id == chip.Id || !Fits(target, chip, gameData))
                return null;

            var candidates = chip.Effects.Where(IsChipEffect).ToArray();
            if (candidates.Length == 0)
                candidates = chip.Effects.Where(GameDataService.IsClientSafeEffect).ToArray();
            if (candidates.Length == 0)
                return null;

            var effect = candidates[random.Next(candidates.Length)];
            foreach (var old in target.Effects.Where(IsChipEffect).ToArray())
                target.Effects.Remove(old);
            target.Effects.Add(effect);

            if (!plr.Inventory.UseOne(chip))
                return null;

            plr.Inventory.SendItemUpdate(target);
            return effect;
        }
    }
}
