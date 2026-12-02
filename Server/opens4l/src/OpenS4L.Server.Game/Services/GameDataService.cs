using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using Logging;
using Microsoft.Extensions.Hosting;
using OpenS4L.Database;
using OpenS4L.Server.Game.Data;

namespace OpenS4L.Server.Game.Services
{
    public partial class GameDataService : IHostedService
    {
        private readonly ILogger _logger;
        private readonly DatabaseService _databaseService;
        private readonly string _resourcePath;

        public ImmutableDictionary<int, LevelInfo> Levels { get; private set; }
        public ImmutableArray<MapInfo> Maps { get; private set; }
        public ImmutableDictionary<uint, ItemEffect> Effects { get; private set; }

        /// <summary>
        /// Effect group ids of the client's effect_match_list.x7 (e.g. 12002 "Attack+12%, EXP+5%").
        /// Items may carry them in place of plain effect ids; the client shows the group.
        /// </summary>
        public ImmutableHashSet<uint> EffectMatches { get; private set; } = ImmutableHashSet<uint>.Empty;

        /// <summary>English names of <see cref="EffectMatches"/> (e.g. 12002 "Attack+12%, EXP+5%").</summary>
        public ImmutableDictionary<uint, string> EffectMatchNames { get; private set; } =
            ImmutableDictionary<uint, string>.Empty;

        /// <summary>True for an effect id the client knows: a plain effect or an effect group.</summary>
        public bool IsKnownEffect(uint id) => Effects.ContainsKey(id) || EffectMatches.Contains(id);

        /// <summary>
        /// Plain effects of each effect group (the EU shop's <c>_eu_new_shop_effect.xml</c>), e.g.
        /// 12002 = 1102303008 (Attack+12%) + 1102800001. Only these may reach the client, see
        /// <see cref="ExpandEffects"/>.
        /// </summary>
        public ImmutableDictionary<uint, uint[]> EffectMatchMembers { get; internal set; } =
            ImmutableDictionary<uint, uint[]>.Empty;

        /// <summary>
        /// The effects an item really carries: effect groups replaced by their plain effects, and ids
        /// the client cannot index dropped (see <see cref="IsClientSafeEffect"/>). Items keep group
        /// ids (ItemBag rewards say Effects="12002"), but the original server sent the members: the
        /// client recognises the group from them (its own copy of the shop effects), while a group id
        /// itself crashes it on entering a room.
        /// </summary>
        public uint[] ExpandEffects(IEnumerable<uint> effects)
        {
            if (effects == null)
                return Array.Empty<uint>();

            var result = new List<uint>();
            foreach (var effect in effects)
            {
                if (EffectMatchMembers.TryGetValue(effect, out var members) && members.Length > 0)
                    result.AddRange(members.Where(IsClientSafeEffect));
                else if (IsClientSafeEffect(effect))
                    result.Add(effect);
            }

            return result.Distinct().ToArray();
        }

        public static string EffectSetKey(IEnumerable<uint> effects)
        {
            return string.Join(",", effects.Distinct().OrderBy(x => x));
        }

        /// <summary>
        /// Makes the shop effect groups carry exactly the effects items get. The S8 client colours an item by
        /// the grade (item_grade.x7) of the shop effect group whose effects equal the item's (same count, same
        /// ids, any order: FUN_009a0360 -> FUN_010c6010, first match in key order); without a match it takes the
        /// best grade of the single effects, e.g. 1299600007 (RARE, yellow) for a Force Pack of group 21001.
        /// The shop data's members can be older than the EU shop's (_eu_new_shop_effect.xml), and they can hold
        /// ids items drop (<see cref="ExpandEffects"/>), so a group gets the members of its PreviewEffect when the
        /// EU shop has it, and its own members expanded the same way otherwise.
        /// </summary>
        internal void NormalizeShopEffects()
        {
            var legacy = new Dictionary<string, uint[]>();
            foreach (var group in ShopEffects.Values)
            {
                var old = group.Effects.Select(x => x.Effect).Where(x => x != 0).ToArray();
                var fixedEffects = EffectMatchMembers.ContainsKey(group.PreviewEffect)
                    ? ExpandEffects(new[] { group.PreviewEffect })
                    : ExpandEffects(old);
                if (EffectSetKey(fixedEffects) == EffectSetKey(old))
                    continue;

                // An old set several groups had can't be told apart: such items keep it.
                var expandedOld = ExpandEffects(old);
                var oldKey = EffectSetKey(expandedOld);
                if (expandedOld.Length > 0 && oldKey != EffectSetKey(fixedEffects))
                    legacy[oldKey] = legacy.ContainsKey(oldKey) ? null : fixedEffects;

                var ids = group.Effects.Select(x => x.Id).ToArray();
                group.Effects = fixedEffects
                    .Select((x, i) => new ShopEffect(i < ids.Length ? ids[i] : -(group.Id * 100 + i), x))
                    .ToList();
            }

            // Every effect group the client knows goes to it, used by a listing or not: items from capsules
            // and set boxes carry groups (Force Packs 10002..29001) no listing has, and without the group the
            // client can't find their colour.
            var previews = ShopEffects.Values.Select(x => x.PreviewEffect).ToHashSet();
            var nextId = ShopEffects.Keys.DefaultIfEmpty(0).Max() + 1;
            var added = new Dictionary<int, ShopEffectGroup>();
            foreach (var key in EffectMatches.Where(x => EffectMatchMembers.ContainsKey(x) && !previews.Contains(x))
                         .OrderBy(x => x))
            {
                var members = ExpandEffects(new[] { key });
                if (members.Length == 0)
                    continue;

                var id = nextId++;
                added[id] = new ShopEffectGroup(id, EffectMatchNames.GetValueOrDefault(key, key.ToString()), key,
                    members.Select((x, i) => new ShopEffect(-(id * 100 + i), x)).ToList());
            }

            if (added.Count > 0)
                ShopEffects = ShopEffects.AddRange(added);

            // An old set that is also some group's fixed set is that group's, not a legacy one.
            var current = ShopEffects.Values.Select(x => EffectSetKey(x.Effects.Select(e => e.Effect)))
                .ToImmutableHashSet();
            EffectSetGroups = ShopEffects.Values.Where(x => x.Effects.Count > 0)
                .GroupBy(x => EffectSetKey(x.Effects.Select(e => e.Effect)))
                .ToImmutableDictionary(x => x.Key, x => x.Min(g => g.PreviewEffect));
            LegacyEffectSets = legacy.Where(x => x.Value != null && !current.Contains(x.Key))
                .ToImmutableDictionary(x => x.Key, x => x.Value);

            var shared = ShopEffects.Values.Where(x => x.Effects.Count > 0)
                .GroupBy(x => EffectSetKey(x.Effects.Select(e => e.Effect)))
                .Where(x => x.Select(g => g.PreviewEffect).Distinct().Count() > 1)
                .ToList();
            foreach (var set in shared)
            {
                _logger.Debug("Effect groups {Groups} share effects {Effects}: the client colours them as the first",
                    string.Join(",", set.Select(x => x.PreviewEffect).Distinct().OrderBy(x => x)), set.Key);
            }

            _logger.Information(
                "Effect groups normalized: {Added} client groups added, {Legacy} old effect sets moved, {Shared} shared sets",
                added.Count, LegacyEffectSets.Count, shared.Count);
        }

        /// <summary>Effect sets of the shop effect groups (<see cref="EffectSetKey"/>) and the group that has it.</summary>
        public ImmutableDictionary<string, uint> EffectSetGroups { get; private set; } =
            ImmutableDictionary<string, uint>.Empty;

        /// <summary>
        /// The effects an item carries: expanded (<see cref="ExpandEffects"/>), moved off a set the shop data
        /// had before (<see cref="LegacyEffectSets"/>), and, for a costume whose set matches no group, its
        /// costume effects moved to its own slot when that makes it a group's set. Costume effect ids carry the
        /// slot (11 SS TTT LLL, e.g. 1102800001 = pants EXP+5%); the reward table sometimes gives another slot's
        /// id of the same stat (1100800001 on pants), which the EU shop's group (12002 = 1102303008 +
        /// 1102800001) doesn't have, so the client shows the item as no group.
        /// </summary>
        public uint[] ItemEffects(IEnumerable<uint> effects, ItemNumber itemNumber = default)
        {
            var expanded = ExpandEffects(effects);
            if (expanded.Length == 0)
                return expanded;

            var key = EffectSetKey(expanded);
            if (LegacyEffectSets.TryGetValue(key, out var fixedEffects))
                return fixedEffects;

            if (EffectSetGroups.ContainsKey(key) || itemNumber.Category != ItemCategory.Costume)
                return expanded;

            var slot = (uint)itemNumber.SubCategory;
            var moved = expanded.Select(x => Effects != null && x / 100000000 == 11 && x / 1000000 % 100 != slot &&
                                             Effects.ContainsKey(x - x / 1000000 % 100 * 1000000 + slot * 1000000)
                    ? x - x / 1000000 % 100 * 1000000 + slot * 1000000
                    : x)
                .Distinct().ToArray();
            return EffectSetGroups.ContainsKey(EffectSetKey(moved)) ? moved : expanded;
        }

        /// <summary>
        /// Whether the S8 client can apply an item effect id without corrupting its memory. In a room
        /// it sorts every equipped item's effects into per-type lists (FUN_00b76f40): the type is
        /// (id / 1000) % 1000, FUN_00b77130 picks the list array (type &lt; 1: one list, 2..364: 65 lists,
        /// 366..614: 15 lists, otherwise the effect is skipped) and FUN_0106a9f0 the index (type - 300
        /// up to 360, type - 600 for 362..614, -1 otherwise). An index outside its array is not checked:
        /// a group id such as 12002 (type 12, index -288) writes a vector entry before the array and the
        /// client later dies in std::vector::push_back (0x005319CC).
        /// </summary>
        public static bool IsClientSafeEffect(uint effect)
        {
            var type = (int)(effect / 1000 % 1000);
            if (type < 1)
                return true; // the single list at index 0

            int arrayLength;
            if (type >= 2 && type <= 0x16c)
                arrayLength = 0x41;
            else if (type >= 0x16e && type <= 0x266)
                arrayLength = 0xf;
            else
                return true; // no list: the client skips the effect

            int index;
            if (type >= 2 && type <= 0x168)
                index = type - 300;
            else if (type >= 0x16a && type <= 0x266)
                index = type - 600;
            else if (type >= 800 && type <= 0x32a)
                index = type - 800;
            else
                index = -1;

            return index >= 0 && index < arrayLength;
        }
        /// <summary>The running card season, null when the client data has none.</summary>
        public CardSeason CardSeason { get; internal set; }

        /// <summary>Enchant tables and effect pool (see <see cref="Enchant"/>).</summary>
        public EnchantData Enchant { get; internal set; }

        /// <summary>Collection books the client can show (see <see cref="LoadCollectBook"/>).</summary>
        public IDictionary<uint, CollectBookInfo> CollectBooks { get; internal set; } =
            new Dictionary<uint, CollectBookInfo>();

        /// <summary>Collect_Book_Update_Info_Ack content: data (LZO or raw), lengths, version.</summary>
        public (byte[] Data, int CompressedLength, int DecompressedLength, string Version) CollectBookClientData
        {
            get;
            internal set;
        } = (Array.Empty<byte>(), 0, 0, "0");

        public ImmutableDictionary<ItemNumber, ItemInfo> Items { get; private set; }
        public ImmutableArray<DefaultItem> DefaultItems { get; private set; }
        public ImmutableDictionary<string, GameTempo> GameTempos { get; private set; }
        public ImmutableDictionary<int, EquipLimitInfo> EquipLimits { get; private set; }
        public ImmutableDictionary<ItemNumber, CapsuleInfo> Capsules { get; private set; } =
            ImmutableDictionary<ItemNumber, CapsuleInfo>.Empty;

        // Shop data
        public ImmutableDictionary<ItemNumber, ShopItem> ShopItems { get; private set; }
        public ImmutableDictionary<int, ShopEffectGroup> ShopEffects { get; internal set; }

        /// <summary>
        /// Effect sets the shop data gave a group before <see cref="NormalizeShopEffects"/> fixed it, mapped to
        /// the fixed members (key: <see cref="EffectSetKey"/>). Items bought before keep the old set in the
        /// database and are moved to the fixed one when loaded.
        /// </summary>
        public ImmutableDictionary<string, uint[]> LegacyEffectSets { get; private set; } =
            ImmutableDictionary<string, uint[]>.Empty;

        public ImmutableDictionary<int, ShopPriceGroup> ShopPrices { get; private set; }

        /// <summary>Weapons the client has no model for (no scene in their own _eu_weapon.x7 entry).</summary>
        public ImmutableHashSet<ItemNumber> WeaponsWithoutModel { get; internal set; } =
            ImmutableHashSet<ItemNumber>.Empty;

        /// <summary>False for an item the client would show without a model (see <see cref="WeaponsWithoutModel"/>).</summary>
        public bool HasClientModel(ItemNumber itemNumber) => !WeaponsWithoutModel.Contains(itemNumber);

        /// <summary>
        /// Switches off the shop listings of items without a client model: the shop doesn't offer them and
        /// giveall skips them (owned ones stay usable). Capsules leave them out (<see cref="CapsuleOpener"/>).
        /// </summary>
        internal void HideItemsWithoutModel()
        {
            var hidden = 0;
            foreach (var item in ShopItems.Values.Where(x => !HasClientModel(x.ItemNumber)))
            {
                foreach (var info in item.ItemInfos.Where(x => x.IsEnabled))
                {
                    info.IsEnabled = false;
                    hidden++;
                }
            }

            if (hidden > 0)
                _logger.Information("Hid {Count} shop listings of items without a client model", hidden);
        }
        public ImmutableDictionary<int, LevelReward> LevelRewards { get; private set; }
        public string ShopVersion { get; private set; }

        public GameDataService(ILogger<GameDataService> logger, DatabaseService databaseService)
        {
            _logger = logger;
            _databaseService = databaseService;
            _resourcePath = Path.Combine(Program.BaseDirectory, "data");
        }

        public DefaultItem GetDefaultItem(CharacterGender gender, CostumeSlot slot, byte variation)
        {
            return DefaultItems.FirstOrDefault(item =>
                item.Gender == gender && item.Variation == variation &&
                item.ItemNumber.SubCategory == (byte)slot);
        }

        public ShopItem GetShopItem(ItemNumber itemNumber)
        {
            ShopItems.TryGetValue(itemNumber, out var item);
            return item;
        }

        public ShopItemInfo GetShopItemInfo(ItemNumber itemNumber, ItemPriceType priceType)
        {
            var item = GetShopItem(itemNumber);
            return item?.GetItemInfo(priceType);
        }

        public LevelInfo GetLevelFromExperience(uint experience)
        {
            return Levels.Values
                       .OrderBy(levelInfo => levelInfo.Level)
                       .FirstOrDefault(levelInfo => experience >= levelInfo.TotalExperience &&
                                                    experience < levelInfo.TotalExperience + levelInfo.ExperienceToNextLevel)
                   ?? Levels.Last().Value;
        }

        /// <summary>
        /// Finds a map by the id the client sends (a byte) and the game rule.
        /// The game rule is needed because the random placeholders collide with real maps once
        /// truncated (999 -> 231). If no map matches the game rule, any map with the id is returned
        /// so callers can still tell "invalid game rule" apart from "invalid map".
        /// </summary>
        public MapInfo GetMap(byte mapId, GameRule gameRule)
        {
            var maps = Maps.Where(x => x.WireId == mapId).ToArray();
            return maps.Where(x => x.GameRule == gameRule).OrderBy(x => x.IsRandom).FirstOrDefault()
                   ?? maps.OrderBy(x => x.IsRandom).FirstOrDefault();
        }

        /// <summary>
        /// Picks a random enabled real map for the given game rule.
        /// Maps that can hold <paramref name="playerLimit"/> players are preferred.
        /// </summary>
        /// <returns>null when there is no enabled map for the game rule</returns>
        public MapInfo GetRandomMap(GameRule gameRule, int playerLimit = 0)
        {
            var maps = Maps
                .Where(x => !x.IsRandom && x.IsEnabled && x.GameRule == gameRule && x.Id <= byte.MaxValue)
                .ToArray();
            var fitting = maps.Where(x => x.PlayerLimit >= playerLimit).ToArray();
            if (fitting.Length > 0)
                maps = fitting;

            return maps.Length == 0 ? null : maps[Random.Shared.Next(maps.Length)];
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            LoadLevels();
            LoadMaps();
            LoadEffects();
            LoadItems();
            LoadDefaultItems();
            LoadGameTempos();
            LoadEquipLimits();
            LoadCapsules();
            LoadCardSystem();
            LoadCollectBook();
            LoadEnchant();
            LoadRandomShop();
            await LoadShop();
            await LoadLevelRewards();
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        private T Deserialize<T>(string fileName)
        {
            var serializer = new XmlSerializer(typeof(T));

            var path = Path.Combine(_resourcePath, fileName.Replace('/', Path.DirectorySeparatorChar));
            using (var r = new StreamReader(path))
                return (T)serializer.Deserialize(r);
        }

        private byte[] GetBytes(string fileName)
        {
            var path = Path.Combine(_resourcePath, fileName.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
    }
}
