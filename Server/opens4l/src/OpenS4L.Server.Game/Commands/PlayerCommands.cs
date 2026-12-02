using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OpenS4L.Common;
using OpenS4L.Server.Game.Data;
using OpenS4L.Server.Game.Services;

namespace OpenS4L.Server.Game.Commands
{
    /// <summary>
    /// Administrator commands that change a player's money, level and inventory.
    /// Every command takes an optional target (account id or nickname) and defaults to the caller.
    /// </summary>
    internal class PlayerCommands : ICommandHandler
    {
        private readonly PlayerManager _playerManager;
        private readonly GameDataService _gameDataService;

        public PlayerCommands(PlayerManager playerManager, GameDataService gameDataService)
        {
            _playerManager = playerManager;
            _gameDataService = gameDataService;
        }

        [Command(
            CommandUsage.Player | CommandUsage.Console,
            SecurityLevel.Administrator,
            "Usage: pen <amount> [accountId or nickname]"
        )]
        public async Task<bool> Pen(Player plr, string[] args)
        {
            if (!TryParseAmountAndTarget(plr, args, out var amount, out var target))
                return false;
            if (target == null)
                return false;

            target.PEN = amount;
            target.SendMoneyUpdate();
            this.Reply(plr, $"{target.Account.Nickname}: PEN={target.PEN}");
            return true;
        }

        [Command(
            CommandUsage.Player | CommandUsage.Console,
            SecurityLevel.Administrator,
            "Usage: ap <amount> [accountId or nickname]"
        )]
        public async Task<bool> Ap(Player plr, string[] args)
        {
            if (!TryParseAmountAndTarget(plr, args, out var amount, out var target))
                return false;
            if (target == null)
                return false;

            target.AP = amount;
            target.SendMoneyUpdate();
            this.Reply(plr, $"{target.Account.Nickname}: AP={target.AP}");
            return true;
        }

        [Command(
            CommandUsage.Player | CommandUsage.Console,
            SecurityLevel.Administrator,
            "Usage: exp <amount> [accountId or nickname]  (adds experience, levels up normally)"
        )]
        public async Task<bool> Exp(Player plr, string[] args)
        {
            if (!TryParseAmountAndTarget(plr, args, out var amount, out var target))
                return false;
            if (target == null)
                return false;

            target.GainExperience(amount);
            target.SendExperienceUpdate();
            this.Reply(plr,
                $"{target.Account.Nickname}: level={target.Level} exp={target.TotalExperience}");
            return true;
        }

        [Command(
            CommandUsage.Player | CommandUsage.Console,
            SecurityLevel.Administrator,
            "Usage: level <level> [accountId or nickname]"
        )]
        public async Task<bool> Level(Player plr, string[] args)
        {
            if (!TryParseAmountAndTarget(plr, args, out var level, out var target))
                return false;
            if (target == null)
                return false;

            var levelInfo = _gameDataService.Levels.GetValueOrDefault((int)level);
            if (levelInfo == null)
            {
                this.ReplyError(plr, $"Level {level} not found (0-{_gameDataService.Levels.Keys.Max()})");
                return true;
            }

            target.TotalExperience = levelInfo.TotalExperience;
            target.SendExperienceUpdate();
            this.Reply(plr,
                $"{target.Account.Nickname}: level={target.Level} exp={target.TotalExperience}");
            return true;
        }

        [Command(
            CommandUsage.Player | CommandUsage.Console,
            SecurityLevel.Administrator,
            "Usage: item <itemNumber> [accountId or nickname]  (gives a permanent copy of a shop item)"
        )]
        public async Task<bool> Item(Player plr, string[] args)
        {
            if (args.Length < 1 || args.Length > 2 || !uint.TryParse(args[0], out var number))
                return false;

            var target = ResolveTarget(plr, args.Length == 2 ? args[1] : null);
            if (target == null)
                return false;

            var item = target.Inventory.CreateFromShop(new ItemNumber(number));
            if (item == null)
            {
                this.ReplyError(plr, $"Item {number} is not in the shop or has no enabled price");
                return true;
            }

            this.Reply(plr, $"{target.Account.Nickname}: got item {number} (id {item.Id})");
            return true;
        }

        /// <summary>giveall filters: name -> item categories.</summary>
        public static readonly IReadOnlyDictionary<string, ItemCategory[]> GiveAllGroups = new Dictionary<string, ItemCategory[]>
        {
            ["all"] = null,
            ["costume"] = new[] { ItemCategory.Costume },
            ["weapon"] = new[] { ItemCategory.Weapon },
            ["skill"] = new[] { ItemCategory.Skill },
            ["capsule"] = new[] { ItemCategory.OneTimeUse },
            ["boost"] = new[] { ItemCategory.Boost },
            ["coupon"] = new[] { ItemCategory.Coupon },
            ["chip"] = new[] { ItemCategory.EsperChip },
            ["card"] = new[] { ItemCategory.Card }
        };

        /// <summary>
        /// What giveall hands out: every item the shop lists (a listing switched on). The shop lists
        /// only what the client can show (provision.py hides items without an English name, icon
        /// or weapon data), so this is the set of items the client handles. Items for the other
        /// gender than all of the player's characters, items the player already has and
        /// <paramref name="categories"/> outside the filter are skipped.
        /// </summary>
        public static List<ShopItem> GiveAllItems(Player plr, GameDataService gameData, ItemCategory[] categories)
        {
            var genders = plr.CharacterManager.Select(c => c.Gender == CharacterGender.Female ? Gender.Female : Gender.Male)
                .ToHashSet();
            var owned = plr.Inventory.Select(x => x.ItemNumber).ToHashSet();
            return gameData.ShopItems.Values
                .Where(x => x.ItemInfos.Any(i => i.IsEnabled && i.PriceGroup != null))
                .Where(x => categories == null || categories.Contains(x.ItemNumber.Category))
                .Where(x => x.Gender == Gender.None || genders.Count == 0 || genders.Contains(x.Gender))
                .Where(x => !owned.Contains(x.ItemNumber))
                .OrderBy(x => x.ItemNumber.Id)
                .ToList();
        }

        [Command(
            CommandUsage.Player | CommandUsage.Console,
            SecurityLevel.GameMaster,
            "Usage: giveall [all|costume|weapon|skill|capsule|boost|coupon|chip|card] [accountId or nickname]  (one of every shop item the player lacks)"
        )]
        public async Task<bool> GiveAll(Player plr, string[] args)
        {
            if (args.Length > 2)
                return false;

            var group = "all";
            string targetArg = null;
            foreach (var arg in args)
            {
                if (GiveAllGroups.ContainsKey(arg.ToLowerInvariant()))
                    group = arg.ToLowerInvariant();
                else if (targetArg == null)
                    targetArg = arg;
                else
                    return false;
            }

            var target = ResolveTarget(plr, targetArg);
            if (target == null)
                return false;

            var given = 0;
            var failed = new List<uint>();
            foreach (var shopItem in GiveAllItems(target, _gameDataService, GiveAllGroups[group]))
            {
                if (target.Inventory.CreateFromShop(shopItem.ItemNumber) != null)
                    ++given;
                else
                    failed.Add(shopItem.ItemNumber.Id);
            }

            this.Reply(plr, $"{target.Account.Nickname}: got {given} items ({group})" +
                            (failed.Count > 0 ? $", {failed.Count} could not be created: {string.Join(",", failed.Take(20))}" : ""));
            return true;
        }

        /// <summary>
        /// Deletes the player's items of the given categories (all when null). Worn items are taken off first.
        /// The character slot coupon (6000015) is kept: it unlocks the extra character slots.
        /// </summary>
        public static int ClearItems(Player plr, ItemCategory[] categories)
        {
            var items = plr.Inventory
                .Where(x => categories == null || categories.Contains(x.ItemNumber.Category))
                .Where(x => x.ItemNumber != (ItemNumber)6000015)
                .ToList();
            var removed = 0;
            foreach (var item in items)
            {
                item.CharacterInventory?.Remove(item);
                if (plr.Inventory.Remove(item))
                    ++removed;
            }

            return removed;
        }

        [Command(
            CommandUsage.Player | CommandUsage.Console,
            SecurityLevel.GameMaster,
            "Usage: clearinv [all|costume|weapon|skill|capsule|boost|coupon|chip|card] [accountId or nickname]  (deletes those items, cannot be undone)"
        )]
        public async Task<bool> ClearInv(Player plr, string[] args)
        {
            if (args.Length < 1 || args.Length > 2 || !GiveAllGroups.ContainsKey(args[0].ToLowerInvariant()))
                return false;

            var group = args[0].ToLowerInvariant();
            var target = ResolveTarget(plr, args.Length == 2 ? args[1] : null);
            if (target == null)
                return false;

            var removed = ClearItems(target, GiveAllGroups[group]);
            this.Reply(plr, $"{target.Account.Nickname}: deleted {removed} items ({group})");
            return true;
        }

        private bool TryParseAmountAndTarget(Player plr, string[] args, out uint amount, out Player target)
        {
            target = null;
            amount = 0;
            if (args.Length < 1 || args.Length > 2 || !uint.TryParse(args[0], out amount))
                return false;

            target = ResolveTarget(plr, args.Length == 2 ? args[1] : null);
            return true;
        }

        private Player ResolveTarget(Player plr, string arg)
        {
            Player target;
            if (arg == null)
                target = plr;
            else
                target = ulong.TryParse(arg, out var id) ? _playerManager[id] : _playerManager.GetByNickname(arg);

            if (target == null)
                this.ReplyError(plr, arg == null ? "Give a target from the console" : "Player not found");

            return target;
        }
    }
}
