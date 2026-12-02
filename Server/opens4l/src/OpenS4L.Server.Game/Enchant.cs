using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using OpenS4L.Server.Game.Data;
using OpenS4L.Server.Game.Services;

namespace OpenS4L.Server.Game
{
    /// <summary>One enchant effect of the client's <c>xml/effect_list.x7</c> (main_type 3).</summary>
    public class EnchantEffect
    {
        public uint Id { get; set; }

        /// <summary>1 costume, 2 weapon</summary>
        public int Upper { get; set; }

        /// <summary>Costume slot, or the weapon category of _eu_weapon.x7 (99 = every weapon)</summary>
        public int Lower { get; set; }

        public int Level { get; set; }
        public int SelectProb { get; set; }

        /// <summary>Effects of one family differ only in their level: id = family + level.</summary>
        public uint Family => Id - (uint)Level;
    }

    /// <summary>
    /// The enchant system (S8 client <c>xml/enchant_data.x7</c>, <c>xml/effect_list.x7</c>). Confirmed by the
    /// client data and the old Fandom table: mastery (MP) grows by 20 a minute while the item is worn; at the
    /// step's need the item can be enchanted for the step's PEN; the attempt resets every enchant with the step's
    /// reset chance (unit 1/10,000,000), otherwise adds a random effect of the item's slot or levels one up; a
    /// jackpot (bonus_prob, 5%) gives two levels.
    /// </summary>
    public class EnchantData
    {
        public int MasteryPerMinute { get; set; } = 20;
        public int BonusProb { get; set; } = 500000;
        public int ProbUnit { get; set; } = 10000000;
        public int NoticeEnchantCount { get; set; } = 15;

        /// <summary>key: (weapon?, enchant count)</summary>
        public IDictionary<(bool Weapon, int Count), int> MasteryNeed { get; } = new Dictionary<(bool, int), int>();
        public IDictionary<(bool Weapon, int Count), int> Price { get; } = new Dictionary<(bool, int), int>();
        public IDictionary<int, int> ResetProb { get; } = new Dictionary<int, int>();
        public IList<EnchantEffect> Effects { get; set; } = new List<EnchantEffect>();

        public int MaxCount => MasteryNeed.Keys.Select(x => x.Count).DefaultIfEmpty(0).Max();

        public static EnchantData Parse(XDocument enchant, XDocument effects)
        {
            var data = new EnchantData();
            var config = enchant.Descendants("enchant_config").Elements("data").FirstOrDefault();
            if (config != null)
            {
                data.MasteryPerMinute = (int?)config.Attribute("mastery_per_min") ?? data.MasteryPerMinute;
                data.BonusProb = (int?)config.Attribute("bonus_prob") ?? data.BonusProb;
                data.ProbUnit = (int?)config.Attribute("prob_unit") ?? data.ProbUnit;
                data.NoticeEnchantCount = (int?)config.Attribute("notice_enchant_cnt") ?? data.NoticeEnchantCount;
            }

            foreach (var x in enchant.Descendants("mastery_need"))
                data.MasteryNeed[(IsWeapon(x), (int)x.Attribute("enchant_cnt"))] = (int)x.Attribute("durability");

            foreach (var x in enchant.Descendants("enchant_price"))
                data.Price[(IsWeapon(x), (int)x.Attribute("enchant_cnt"))] = (int)x.Attribute("enchant_price");

            foreach (var x in enchant.Descendants("enchant_reset_prob"))
                data.ResetProb[(int)x.Attribute("enchant_cnt")] = (int)x.Attribute("durability");

            data.Effects = effects?.Descendants("item_effect")
                .Where(x => (int?)x.Attribute("main_type") == 3)
                .Select(x => new EnchantEffect
                {
                    Id = (uint)x.Attribute("effect_id"),
                    Upper = (int)x.Attribute("upper_category"),
                    Lower = (int)x.Attribute("lower_category"),
                    Level = (int)x.Attribute("effect_level"),
                    SelectProb = (int)x.Attribute("select_prob")
                })
                .Where(x => GameDataService.IsClientSafeEffect(x.Id))
                .ToList() ?? new List<EnchantEffect>();
            return data;
        }

        private static bool IsWeapon(XElement x)
        {
            return string.Equals((string)x.Attribute("item_type"), "weapon", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static class Enchant
    {
        // EnchantEnchantItemAck results (client FUN_00d34850): 0..4 errors, 5..8 shown after the animation.
        // 6 and 7 show the effect name; 6 success and 7 jackpot. 5 reset and 8 insurance are estimated.
        public const int ResultError = 0;
        public const int ResultNoPEN = 1;
        public const int ResultNotReady = 2;
        public const int ResultReset = 5;
        public const int ResultSuccess = 6;
        public const int ResultJackpot = 7;
        public const int ResultInsured = 8;

        // Support items (client item names / eu2019 effect ids).
        public static readonly ItemNumber LuckyJackpotUp = 4070001; // 1999808001 jackpot chance x2
        public static readonly ItemNumber LuckyEnchantUp = 4080001; // 1999809001 success +10%
        public static readonly ItemNumber LuckyEnchantUpPlus = 4080002; // 1999809002 success +20%
        public static readonly ItemNumber ResetInsurance = 4080003; // 1999810001 prevents a reset
        public static readonly ItemNumber MasteryUp = 5030001; // 1999807001 MP +50%
        public static readonly ItemNumber MasteryUpPlus = 5030002; // 1999807002 MP +100%

        public static bool CanEnchant(PlayerItem item)
        {
            return item.ItemNumber.Category == ItemCategory.Weapon || item.ItemNumber.Category == ItemCategory.Costume;
        }

        public static int MasteryNeed(EnchantData data, PlayerItem item)
        {
            var key = (item.ItemNumber.Category == ItemCategory.Weapon, (int)item.EnchantLevel + 1);
            return data.MasteryNeed.TryGetValue(key, out var need) ? need : 0;
        }

        /// <summary>Adds play time mastery; returns true when the gauge changed.</summary>
        public static bool AddMastery(EnchantData data, PlayerItem item, double minutes, double multiplier)
        {
            if (!CanEnchant(item) || minutes <= 0)
                return false;

            var need = MasteryNeed(data, item);
            if (need <= 0 || item.EnchantMP >= need)
                return false;

            var gain = (uint)Math.Max(0, minutes * data.MasteryPerMinute * multiplier);
            if (gain == 0)
                return false;

            item.EnchantMP = (uint)Math.Min(need, item.EnchantMP + gain);
            return true;
        }

        public static double MasteryMultiplier(Player plr)
        {
            if (plr.Inventory.Any(x => x.ItemNumber == MasteryUpPlus && !x.IsExpired))
                return 2;

            return plr.Inventory.Any(x => x.ItemNumber == MasteryUp && !x.IsExpired) ? 1.5 : 1;
        }

        /// <summary>The enchant effects the item can get (its costume slot, or its weapon category and 99).</summary>
        public static IList<EnchantEffect> Pool(EnchantData data, GameDataService gameData, PlayerItem item)
        {
            if (item.ItemNumber.Category == ItemCategory.Costume)
                return data.Effects.Where(x => x.Upper == 1 && x.Lower == item.ItemNumber.SubCategory).ToList();

            var category = gameData.Items.TryGetValue(item.ItemNumber, out var info) && info is ItemInfoWeapon weapon
                ? weapon.Category
                : -1;
            return data.Effects.Where(x => x.Upper == 2 && (x.Lower == 99 || x.Lower == category)).ToList();
        }

        /// <summary>
        /// Picks the effect a successful enchant gives: a new family at level 1 or the next level of a family the
        /// item has, weighted by select_prob. Returns (old effect or 0, new effect) or null when nothing is left.
        /// </summary>
        public static (uint Old, uint New)? Roll(IList<EnchantEffect> pool, IEnumerable<uint> itemEffects, int levels,
            Random random)
        {
            var byId = pool.ToDictionary(x => x.Id);
            var current = itemEffects.Where(byId.ContainsKey).Select(x => byId[x])
                .GroupBy(x => x.Family).ToDictionary(x => x.Key, x => x.Max(e => e.Level));

            var candidates = new List<(uint Old, EnchantEffect Next)>();
            foreach (var family in pool.GroupBy(x => x.Family))
            {
                var levelsOf = family.ToDictionary(x => x.Level);
                var level = current.TryGetValue(family.Key, out var l) ? l : 0;
                if (!levelsOf.TryGetValue(level + 1, out var next))
                    continue;

                if (levels > 1 && levelsOf.TryGetValue(level + levels, out var jackpot))
                    next = new EnchantEffect
                    {
                        Id = jackpot.Id, Upper = jackpot.Upper, Lower = jackpot.Lower, Level = jackpot.Level,
                        SelectProb = next.SelectProb
                    };

                if (next.SelectProb <= 0)
                    continue;

                candidates.Add((level == 0 ? 0 : family.Key + (uint)level, next));
            }

            if (candidates.Count == 0)
                return null;

            var roll = random.Next(candidates.Sum(x => x.Next.SelectProb));
            foreach (var c in candidates)
            {
                roll -= c.Next.SelectProb;
                if (roll < 0)
                    return (c.Old, c.Next.Id);
            }

            return (candidates[^1].Old, candidates[^1].Next.Id);
        }

        public class Outcome
        {
            public int Result { get; set; }
            public uint Effect { get; set; }
            public int Price { get; set; }
        }

        /// <summary>Item_Enchan_Req: enchants <paramref name="item"/> using the optional support item.</summary>
        public static Outcome Apply(Player plr, PlayerItem item, PlayerItem support, EnchantData data,
            GameDataService gameData, Random random)
        {
            if (item == null || !CanEnchant(item) || data == null)
                return new Outcome { Result = ResultError };

            var count = (int)item.EnchantLevel + 1;
            var need = MasteryNeed(data, item);
            if (need <= 0 || item.EnchantMP < need)
                return new Outcome { Result = ResultNotReady };

            var price = data.Price.TryGetValue((item.ItemNumber.Category == ItemCategory.Weapon, count), out var p)
                ? p
                : 0;
            if (plr.PEN < price)
                return new Outcome { Result = ResultNoPEN };

            var pool = Pool(data, gameData, item);
            var supportNumber = support?.ItemNumber ?? 0;
            var jackpotChance = data.BonusProb * (supportNumber == LuckyJackpotUp ? 2 : 1);
            var jackpot = random.Next(data.ProbUnit) < jackpotChance;
            var effect = Roll(pool, item.Effects, jackpot ? 2 : 1, random);
            if (effect == null && jackpot)
            {
                jackpot = false;
                effect = Roll(pool, item.Effects, 1, random);
            }

            if (effect == null)
                return new Outcome { Result = ResultError };

            plr.PEN -= (uint)price;
            if (support != null)
                plr.Inventory.UseOne(support);

            item.EnchantMP = 0;

            // Success chance items lower the reset chance (estimated: by the given share).
            var resetProb = (double)(data.ResetProb.TryGetValue(count, out var r) ? r : 0);
            if (supportNumber == LuckyEnchantUp)
                resetProb *= 0.9;
            else if (supportNumber == LuckyEnchantUpPlus)
                resetProb *= 0.8;

            if (random.Next(data.ProbUnit) < resetProb)
            {
                if (supportNumber == ResetInsurance)
                    return new Outcome { Result = ResultInsured, Price = price };

                foreach (var old in item.Effects.Where(x => pool.Any(e => e.Id == x) || x / 1000000000 == 3).ToList())
                    item.Effects.Remove(old);
                item.EnchantLevel = 0;
                return new Outcome { Result = ResultReset, Price = price };
            }

            if (effect.Value.Old != 0)
                item.Effects.Remove(effect.Value.Old);
            item.Effects.Add(effect.Value.New);
            item.EnchantLevel = (uint)count;
            return new Outcome
            {
                Result = jackpot ? ResultJackpot : ResultSuccess,
                Effect = effect.Value.New,
                Price = price
            };
        }
    }
}
