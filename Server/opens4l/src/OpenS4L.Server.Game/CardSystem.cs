using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using OpenS4L.Network.Data.Game;

namespace OpenS4L.Server.Game
{
    /// <summary>The running card season (client <c>xml/_eu_card_system_info.x7</c>).</summary>
    public class CardSeason
    {
        public int Number { get; set; }

        /// <summary>The season's cards (S8: 8020001..8020010 "S", "4", "L", "E", "a", "G", "U", "e", "fumbi", "S4").</summary>
        public IList<ItemNumber> Cards { get; set; } = new List<ItemNumber>();

        /// <summary>
        /// What completing the set gives. S8 season 2: 4031187 "Unique Skill Capsule", one use.
        /// </summary>
        public ShopItemDto Reward { get; set; }

        /// <summary>play_prob per card (same order as <see cref="Cards"/>): which card a drop gives.</summary>
        public IList<int> PlayProb { get; set; } = new List<int>();

        /// <summary>try_prob per card, read as percent (estimated).</summary>
        public IList<int> TryProb { get; set; } = new List<int>();

        /// <summary>formula: minimum play seconds / players for a drop and the reference time / players.</summary>
        public int PlayLimitTime { get; set; } = 240;
        public int PlayLimitMinCount { get; set; } = 6;
        public int PlayDefaultTime { get; set; } = 600;
        public int PlayDefaultCount { get; set; } = 12;
    }

    /// <summary>
    /// Card_Gamble_Req: trading a full card set for the season reward.
    /// <para>The S8 client (button handler FUN_00bb7a40 -> FUN_00ce6380) sends the request, which
    /// carries nothing, only when every card of the season is in the inventory (FUN_00ce63c0 asks
    /// FUN_00ce6110 per card). Its Card_Gamble_Ack handler (00ef5400) reads Result: 1, 2 and 4
    /// show error messages 0x1a5, 0x1a6, 0x1a7; 3 is success and the ShopItemDto is the item
    /// gained, shown in the reward window (FUN_00ce6460).</para>
    /// <para>Not confirmed: whether one of each card was used up (that is what this does) and the
    /// meaning of the cards' try_prob, which is not applied.</para>
    /// </summary>
    public static class CardSystem
    {
        public const int ResultFailed = 1;
        public const int ResultSuccess = 3;

        public static CardSeason Parse(XDocument doc)
        {
            var root = doc.Root;
            if (root == null || string.Equals((string)root.Attribute("active"), "false", StringComparison.OrdinalIgnoreCase))
                return null;

            var current = (int?)root.Element("current_season")?.Attribute("num") ?? 0;
            var season = root.Elements("season").FirstOrDefault(s => (int?)s.Attribute("num") == current)
                         ?? root.Elements("season").LastOrDefault();
            if (season == null)
                return null;

            var result = new CardSeason { Number = (int?)season.Attribute("num") ?? 0 };
            foreach (var card in season.Elements("card").OrderBy(c => (int?)c.Attribute("num") ?? 0))
            {
                if (uint.TryParse((string)card.Attribute("item_id"), out var id) && id != 0)
                {
                    result.Cards.Add(new ItemNumber(id));
                    result.PlayProb.Add((int?)card.Attribute("play_prob") ?? 0);
                    result.TryProb.Add((int?)card.Attribute("try_prob") ?? 0);
                }
            }

            var formula = root.Element("formula");
            if (formula != null)
            {
                result.PlayLimitTime = (int?)formula.Attribute("play_limit_time") ?? result.PlayLimitTime;
                result.PlayLimitMinCount = (int?)formula.Attribute("play_limit_min_count") ?? result.PlayLimitMinCount;
                result.PlayDefaultTime = (int?)formula.Attribute("play_default_time") ?? result.PlayDefaultTime;
                result.PlayDefaultCount = (int?)formula.Attribute("play_default_count") ?? result.PlayDefaultCount;
            }

            var reward = season.Element("reward");
            if (reward != null && uint.TryParse((string)reward.Attribute("item_id"), out var rewardId) && rewardId != 0)
            {
                result.Reward = new ShopItemDto
                {
                    ItemNumber = new ItemNumber(rewardId),
                    PriceType = (int?)reward.Attribute("shop_id") == 1 ? ItemPriceType.PEN : ItemPriceType.AP,
                    PeriodType = ParsePeriodType((string)reward.Attribute("period_type")),
                    Period = (ushort)Math.Clamp((int?)reward.Attribute("period_value") ?? 0, 0, ushort.MaxValue),
                    Color = (byte)Math.Clamp((int?)reward.Attribute("color") ?? 0, 0, byte.MaxValue),
                    Effect = (uint?)reward.Attribute("effect_id") ?? 0
                };
            }

            return result.Cards.Count == 0 || result.Reward == null ? null : result;
        }

        private static ItemPeriodType ParsePeriodType(string value) => (value ?? "").Trim().ToUpperInvariant() switch
        {
            "HOURS" => ItemPeriodType.Hours,
            "DAYS" => ItemPeriodType.Days,
            "USECNT" => ItemPeriodType.Units,
            _ => ItemPeriodType.None
        };

        /// <summary>
        /// Card drop on the result screen (KR announcements: at most one card a match, more likely the longer
        /// the match). Needs play_limit_time seconds and play_limit_min_count players (client formula). The
        /// chance, estimated: play time / play_default_time x players / play_default_count (each at most 1)
        /// x the card's try_prob in percent; the card is picked by play_prob.
        /// </summary>
        public static ItemNumber? RollDrop(CardSeason season, double playSeconds, int players, Random random)
        {
            if (season == null || season.Cards.Count == 0 || playSeconds < season.PlayLimitTime ||
                players < season.PlayLimitMinCount)
                return null;

            var total = season.PlayProb.Sum();
            if (total <= 0)
                return null;

            var roll = random.Next(total);
            var index = 0;
            for (; index < season.Cards.Count - 1; ++index)
            {
                roll -= season.PlayProb[index];
                if (roll < 0)
                    break;
            }

            var chance = Math.Min(1.0, playSeconds / Math.Max(1, season.PlayDefaultTime)) *
                         Math.Min(1.0, (double)players / Math.Max(1, season.PlayDefaultCount)) *
                         Math.Min(100, season.TryProb.ElementAtOrDefault(index)) / 100.0;
            return random.NextDouble() < chance ? season.Cards[index] : (ItemNumber?)null;
        }

        /// <summary>Uses up one of every card and gives the reward; null (nothing changed) when it can't.</summary>
        public static ShopItemDto Gamble(Player plr, CardSeason season)
        {
            if (season == null)
                return null;

            var cards = new List<PlayerItem>();
            foreach (var card in season.Cards)
            {
                var item = plr.Inventory.FirstOrDefault(x => x.ItemNumber == card && !x.IsExpiredOrUsedUp());
                if (item == null)
                    return null;
                cards.Add(item);
            }

            var r = season.Reward;
            var reward = plr.Inventory.CreateFromShop(r.ItemNumber, r.PeriodType, r.Period, r.Color,
                r.Effect != 0 ? new[] { r.Effect } : null);
            if (reward == null)
                return null;

            foreach (var card in cards)
                plr.Inventory.UseOne(card);

            return new ShopItemDto
            {
                ItemNumber = reward.ItemNumber, PriceType = reward.PriceType, PeriodType = reward.PeriodType,
                Period = reward.Period, Color = reward.Color, Effect = reward.Effects.FirstOrDefault()
            };
        }
    }
}
