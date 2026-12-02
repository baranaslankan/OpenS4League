using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using OpenS4L.Network.Data.Game;
using ProudNet;

namespace OpenS4L.Server.Game
{
    /// <summary>
    /// One book of the collection book (S8 "Collection" window). Data: the official EU shop cache
    /// <c>server/eu2019/_eu_collect_book.xml</c> (<c>collect_book</c> entries: 6 <c>collect</c> items with a colour
    /// and the capsule that sells them, 5 <c>reward</c> slots of type EFFECT / NAMETAGS / NONE).
    /// </summary>
    public class CollectBookInfo
    {
        public const int CollectSlots = 6;
        public const int RewardSlots = 5;

        public uint Key { get; set; }
        public string Type { get; set; } = "EQUIP";
        public string Grade { get; set; } = "NORMAL";
        public string PeriodType { get; set; } = "DAYS";
        public short Period { get; set; }
        public CollectBookEntry[] Collect { get; set; } = new CollectBookEntry[CollectSlots];
        public CollectBookReward[] Rewards { get; set; } = new CollectBookReward[RewardSlots];

        /// <summary>Slots that need an item (key 0 = unused slot).</summary>
        public IEnumerable<int> UsedSlots => Enumerable.Range(0, CollectSlots).Where(i => Collect[i].Item != 0);

        public TimeSpan Duration => PeriodType.Equals("HOURS", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromHours(Period)
            : TimeSpan.FromDays(Period);
    }

    public struct CollectBookEntry
    {
        public uint Item { get; set; }
        public byte Color { get; set; }
        public uint BuyCapsule { get; set; }
    }

    public struct CollectBookReward
    {
        public uint EffectId { get; set; }
        public string Type { get; set; }
    }

    /// <summary>State of a book in BookInfoDto (client field 0xc).</summary>
    public enum CollectBookState
    {
        /// <summary>Items are being registered.</summary>
        Collecting = 1,

        /// <summary>
        /// Every item registered, reward not active. Estimated: the client shows a remaining time for 2, 3 and 4
        /// (FUN_007a8690) and the reward button sends Use_Reward for the book.
        /// </summary>
        Completed = 2,

        /// <summary>The reward was switched to another book before it ran out (Book_Use_Reward_Ack sets 3).</summary>
        Frozen = 3,

        /// <summary>The reward is running (Book_Use_Reward_Ack sets 4 and marks the effect active).</summary>
        Active = 4
    }

    /// <summary>A player's progress on one book.</summary>
    public class PlayerCollectBook
    {
        public uint Key { get; set; }
        public CollectBookState State { get; set; } = CollectBookState.Collecting;
        public uint[] Registered { get; set; } = new uint[CollectBookInfo.CollectSlots];

        /// <summary>When an active reward ends, or when a frozen one is dropped.</summary>
        public DateTimeOffset Expires { get; set; }

        /// <summary>Reward time left when frozen.</summary>
        public TimeSpan Remaining { get; set; }

        public string Serialize()
        {
            return string.Join("|", (int)State, string.Join(",", Registered), Expires.ToUnixTimeSeconds(),
                (long)Remaining.TotalSeconds);
        }

        public static PlayerCollectBook Deserialize(uint key, string value)
        {
            var parts = value.Split('|');
            if (parts.Length != 4)
                return null;

            var registered = parts[1].Split(',').Select(x => uint.TryParse(x, out var v) ? v : 0).ToArray();
            if (registered.Length != CollectBookInfo.CollectSlots)
                return null;

            return new PlayerCollectBook
            {
                Key = key,
                State = (CollectBookState)int.Parse(parts[0], CultureInfo.InvariantCulture),
                Registered = registered,
                Expires = DateTimeOffset.FromUnixTimeSeconds(long.Parse(parts[2], CultureInfo.InvariantCulture)),
                Remaining = TimeSpan.FromSeconds(long.Parse(parts[3], CultureInfo.InvariantCulture))
            };
        }
    }

    public static class CollectBook
    {
        /// <summary>A frozen reward is kept this long (client help text: frozen for 3 days).</summary>
        public static readonly TimeSpan FreezeTime = TimeSpan.FromDays(3);

        public const string SettingPrefix = "collectbook.";

        public static (string Version, IList<CollectBookInfo> Books) Parse(XDocument doc)
        {
            var root = doc.Root;
            var version = (string)root?.Attribute("version") ?? "0";
            var books = new List<CollectBookInfo>();
            foreach (var x in doc.Descendants("collect_book"))
            {
                var book = new CollectBookInfo
                {
                    Key = (uint)x.Attribute("key"),
                    Type = (string)x.Attribute("type") ?? "EQUIP",
                    Grade = (string)x.Attribute("grade") ?? "NORMAL",
                    PeriodType = (string)x.Attribute("period_type") ?? "DAYS",
                    Period = (short)(int)x.Attribute("period")
                };

                var collect = x.Elements("collect").Take(CollectBookInfo.CollectSlots).ToList();
                for (var i = 0; i < collect.Count; ++i)
                {
                    book.Collect[i] = new CollectBookEntry
                    {
                        Item = (uint?)collect[i].Attribute("key") ?? 0,
                        Color = (byte)((int?)collect[i].Attribute("color") ?? 0),
                        BuyCapsule = (uint?)collect[i].Attribute("buycapsulekey") ?? 0
                    };
                }

                var rewards = x.Elements("reward").Take(CollectBookInfo.RewardSlots).ToList();
                for (var i = 0; i < CollectBookInfo.RewardSlots; ++i)
                {
                    book.Rewards[i] = i < rewards.Count
                        ? new CollectBookReward
                        {
                            EffectId = (uint?)rewards[i].Attribute("effect_id") ?? 0,
                            Type = (string)rewards[i].Attribute("reward_type") ?? "NONE"
                        }
                        : new CollectBookReward { Type = "NONE" };
                }

                books.Add(book);
            }

            return (version, books);
        }

        /// <summary>
        /// The data of Collect_Book_Update_Info_Ack in the layout the S8 client reads (FUN_010a7200 -> FUN_010a81e0):
        /// <code>
        /// int count
        /// per book: int key, str type, str grade, str period_type, short period,
        ///           6 x (int item, int buy_capsule, byte color), 5 x (str reward_type, int effect_id)
        /// </code>
        /// Strings are ProudNet strings (FUN_00e01750). The order of the two collect ints is read as
        /// (item, buy capsule): both land in the slot struct next to each other, the item first.
        /// </summary>
        public static byte[] BuildClientData(IList<CollectBookInfo> books)
        {
            using (var w = new BinaryWriter(new MemoryStream()))
            {
                w.Write(books.Count);
                foreach (var book in books)
                {
                    w.Write(book.Key);
                    w.WriteProudString(book.Type);
                    w.WriteProudString(book.Grade);
                    w.WriteProudString(book.PeriodType);
                    w.Write(book.Period);
                    foreach (var entry in book.Collect)
                    {
                        w.Write(entry.Item);
                        w.Write(entry.BuyCapsule);
                        w.Write(entry.Color);
                    }

                    foreach (var reward in book.Rewards)
                    {
                        w.WriteProudString(reward.Type ?? "NONE");
                        w.Write(reward.EffectId);
                    }
                }

                return ((MemoryStream)w.BaseStream).ToArray();
            }
        }

        public static BookInfoDto ToDto(PlayerCollectBook book)
        {
            return new BookInfoDto
            {
                Unk1 = book.Key,
                Unk2 = (int)book.Key,
                Unk3 = (int)book.State,
                Unk4 = book.Registered.Select(x => (int)x).ToArray()
            };
        }

        /// <summary>
        /// BookEffectInfoDto (client struct: byte active, short, int book, int, int, float days left, 5 strings).
        /// Only the book key, the active flag and the days left are known to be used (FUN_007aadf0, FUN_007aa180).
        /// </summary>
        public static BookEffectInfoDto ToEffectDto(CollectBookInfo info, PlayerCollectBook book, DateTimeOffset now)
        {
            var left = book.State == CollectBookState.Active ? book.Expires - now : book.Remaining;
            if (left < TimeSpan.Zero)
                left = TimeSpan.Zero;

            return new BookEffectInfoDto
            {
                Unk1 = (byte)(book.State == CollectBookState.Active ? 1 : 0),
                Unk2 = (int)book.Key,
                Unk3 = info?.Period ?? 0,
                Unk4 = (int)(info?.Rewards.FirstOrDefault().EffectId ?? 0),
                Unk5 = (int)left.TotalDays,
                Unk6 = BitConverter.SingleToInt32Bits((float)left.TotalDays),
                Unk7 = "",
                Unk8 = "",
                Unk9 = "",
                Unk10 = "",
                Unk11 = ""
            };
        }

        /// <summary>
        /// Registers the items of a Collect_Book_Item_Regist_Req. An item counts when the player owns it in the
        /// book's colour; the item is kept (the client only highlights owned items). Returns the books that changed.
        /// </summary>
        public static IList<PlayerCollectBook> Register(IDictionary<uint, CollectBookInfo> books,
            IDictionary<uint, PlayerCollectBook> progress, Func<uint, byte, bool> owns, IEnumerable<BookItemDto> items)
        {
            var changed = new List<PlayerCollectBook>();
            foreach (var item in items ?? Enumerable.Empty<BookItemDto>())
            {
                if (!books.TryGetValue((uint)item.Unk1, out var info))
                    continue;

                if (!progress.TryGetValue(info.Key, out var book))
                {
                    book = new PlayerCollectBook { Key = info.Key };
                    progress[info.Key] = book;
                }

                if (book.State != CollectBookState.Collecting)
                    continue;

                var slot = info.UsedSlots.FirstOrDefault(i => info.Collect[i].Item == (uint)item.Unk2 &&
                                                              info.Collect[i].Color == item.Unk3 &&
                                                              book.Registered[i] == 0, -1);
                if (slot < 0 || !owns(info.Collect[slot].Item, info.Collect[slot].Color))
                    continue;

                book.Registered[slot] = info.Collect[slot].Item;
                if (info.UsedSlots.All(i => book.Registered[i] != 0))
                    book.State = CollectBookState.Completed;

                if (!changed.Contains(book))
                    changed.Add(book);
            }

            return changed;
        }

        /// <summary>
        /// Starts a book's reward (Collect_Book_Use_Reward_Req). A running reward of another book is frozen.
        /// Returns the frozen book (or null), or false when the book can't be used.
        /// </summary>
        public static bool UseReward(IDictionary<uint, CollectBookInfo> books,
            IDictionary<uint, PlayerCollectBook> progress, uint key, DateTimeOffset now, out PlayerCollectBook frozen)
        {
            frozen = null;
            if (!books.TryGetValue(key, out var info) || !progress.TryGetValue(key, out var book))
                return false;

            if (book.State != CollectBookState.Completed && book.State != CollectBookState.Frozen)
                return false;

            frozen = progress.Values.FirstOrDefault(x => x.State == CollectBookState.Active && x.Key != key);
            if (frozen != null)
            {
                frozen.State = CollectBookState.Frozen;
                frozen.Remaining = frozen.Expires - now;
                if (frozen.Remaining < TimeSpan.Zero)
                    frozen.Remaining = TimeSpan.Zero;
                frozen.Expires = now + FreezeTime;
            }

            var duration = book.State == CollectBookState.Frozen ? book.Remaining : info.Duration;
            book.State = CollectBookState.Active;
            book.Expires = now + duration;
            book.Remaining = TimeSpan.Zero;
            return true;
        }

        /// <summary>Drops rewards that ran out (active past its end, frozen past the freeze time).</summary>
        public static IList<PlayerCollectBook> Expire(IDictionary<uint, PlayerCollectBook> progress,
            DateTimeOffset now)
        {
            var expired = progress.Values
                .Where(x => (x.State == CollectBookState.Active || x.State == CollectBookState.Frozen) &&
                            x.Expires <= now)
                .ToList();
            foreach (var book in expired)
                progress.Remove(book.Key);

            return expired;
        }
    }
}
