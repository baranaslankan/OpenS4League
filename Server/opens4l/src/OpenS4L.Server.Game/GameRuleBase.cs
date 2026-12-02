using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Options;
using OpenS4L.Common.Configuration;
using OpenS4L.Network.Data.Game;
using OpenS4L.Network.Message.Game;
using OpenS4L.Network.Message.GameRule;

namespace OpenS4L.Server.Game
{
    public abstract partial class GameRuleBase
    {
        private static readonly EventPipeline<CanStartGameHookEventArgs> s_preCanStartGameHook =
            new EventPipeline<CanStartGameHookEventArgs>();
        private static readonly EventPipeline<HasEnoughPlayersHookEventArgs> s_preHasEnoughPlayersHook =
            new EventPipeline<HasEnoughPlayersHookEventArgs>();

        private readonly GameOptions _gameOptions;

        public abstract GameRule GameRule { get; }
        public abstract bool HasHalfTime { get; }
        public abstract bool HasTimeLimit { get; }

        public Room Room { get; private set; }
        public TeamManager TeamManager => Room.TeamManager;
        public GameRuleStateMachine StateMachine { get; }

        public static event EventPipeline<CanStartGameHookEventArgs>.SubscriberDelegate CanStartGameHook
        {
            add => s_preCanStartGameHook.Subscribe(value);
            remove => s_preCanStartGameHook.Unsubscribe(value);
        }
        public static event EventPipeline<HasEnoughPlayersHookEventArgs>.SubscriberDelegate HasEnoughPlayersHook
        {
            add => s_preHasEnoughPlayersHook.Subscribe(value);
            remove => s_preHasEnoughPlayersHook.Unsubscribe(value);
        }

        protected GameRuleBase(GameRuleStateMachine stateMachine, IOptions<GameOptions> gameOptions)
        {
            StateMachine = stateMachine;
            _gameOptions = gameOptions.Value;
        }

        public virtual void Initialize(Room room)
        {
            Room = room;
            StateMachine.Initialize(this, _CanStartGame, HasHalfTime, HasTimeLimit);
            Room.PlayerJoining += OnPlayerJoining;
            Room.PlayerLeft += OnPlayerLeft;

            foreach (var plr in Room.Players.Values)
                plr.Score = CreateScore(plr);
        }

        public virtual void Cleanup()
        {
            Room.PlayerJoining -= OnPlayerJoining;
            Room.PlayerLeft -= OnPlayerLeft;
        }

        protected internal virtual BriefingPlayer[] CreateBriefingPlayers()
        {
            return Room.Players.Values.Select(CreateBriefingPlayer).ToArray();
        }

        protected internal virtual void OnPlayerIntrude(Player plr)
        {
        }

        protected internal virtual void OnResult()
        {
            var briefing = Room.GetBriefing();
            briefing.WinnerTeam = GetWinnerTeam().Id;

            // Result calculations exp, pen, item durability
            foreach (var plr in TeamManager.PlayersPlaying)
            {
                var (expGain, bonusExpGain) = CalculateExperienceGained(plr);
                var (penGain, bonusPENGain) = CalculatePENGained(plr);

                var briefingPlayer = briefing.Players.First(x => x.AccountId == plr.Account.Id);
                briefingPlayer.ExperienceGained = expGain;
                briefingPlayer.BonusExperienceGained = bonusExpGain;
                briefingPlayer.PENGained = penGain;
                briefingPlayer.BonusPENGained = bonusPENGain;
                if (_gameOptions.PENRewards?.SendResultBonusFlags == true && penGain > 0)
                    briefingPlayer.BonusFlags = GetResultBonusFlags(plr);

                if (expGain > 0)
                {
                    var levelUp = plr.GainExperience(briefingPlayer.ExperienceGained + briefingPlayer.BonusExperienceGained);
                    briefingPlayer.LevelUp = levelUp;
                }

                if (penGain > 0)
                {
                    plr.PEN += penGain + bonusPENGain;
                    plr.SendMoneyUpdate();
                }

                // Durability loss based on play time
                var itemDurabilityUpdate = new List<(PlayerItem item, int loss)>();
                foreach (var character in plr.CharacterManager)
                {
                    if (plr.CharacterStartPlayTime[character.Slot] == default)
                        continue;

                    var playTime = plr.GetCharacterPlayTime(character.Slot);
                    var loss = (int)playTime.TotalMinutes * _gameOptions.DurabilityLossPerMinute;
                    loss += (int)plr.Score.Deaths * _gameOptions.DurabilityLossPerDeath;

                    foreach (var item in character.Weapons.GetItems()
                        .Where(item => item != null && item.Durability != -1))
                    {
                        itemDurabilityUpdate.Add((item, item.LoseDurability(loss)));
                    }

                    foreach (var item in character.Costumes.GetItems()
                        .Where(item => item != null && item.Durability != -1))
                    {
                        itemDurabilityUpdate.Add((item, item.LoseDurability(loss)));
                    }

                    foreach (var item in character.Skills.GetItems()
                        .Where(item => item != null && item.Durability != -1))
                    {
                        itemDurabilityUpdate.Add((item, item.LoseDurability(loss)));
                    }
                }

                // Season card drop (at most one a match)
                var cardSeason = Room.GameDataService?.CardSeason;
                if (cardSeason != null)
                {
                    var playSeconds = plr.CharacterManager
                        .Where(c => plr.CharacterStartPlayTime[c.Slot] != default)
                        .Sum(c => plr.GetCharacterPlayTime(c.Slot).TotalSeconds);
                    var card = CardSystem.RollDrop(cardSeason, playSeconds, TeamManager.PlayersPlaying.Count(),
                        System.Random.Shared);
                    if (card != null)
                        plr.Inventory.CreateFromShop(card.Value, ItemPeriodType.Units, 1, 0, null);
                }

                // Enchant mastery for the worn weapons and costumes (20 MP a minute, enchant_data.x7)
                var enchant = Room.GameDataService?.Enchant;
                if (enchant != null)
                {
                    var gauges = new List<EnchantGaugeDto>();
                    var multiplier = Enchant.MasteryMultiplier(plr);
                    foreach (var character in plr.CharacterManager)
                    {
                        if (plr.CharacterStartPlayTime[character.Slot] == default)
                            continue;

                        var minutes = plr.GetCharacterPlayTime(character.Slot).TotalMinutes;
                        foreach (var item in character.Weapons.GetItems().Concat(character.Costumes.GetItems())
                                     .Where(item => item != null))
                        {
                            if (Enchant.AddMastery(enchant, item, minutes, multiplier))
                            {
                                gauges.Add(new EnchantGaugeDto
                                {
                                    Unk1 = item.Id,
                                    Unk2 = (int)item.EnchantMP,
                                    Unk3 = (byte)(item.EnchantMP >= Enchant.MasteryNeed(enchant, item) ? 1 : 0)
                                });
                            }
                        }
                    }

                    if (gauges.Count > 0)
                        plr.Session.Send(new EnchantRefreshEnchantGaugeAckMessage { Unk = gauges.ToArray() });
                }

                plr.Session.Send(new ItemDurabilityItemAckMessage(
                    itemDurabilityUpdate
                        .Where(x => x.loss > 0)
                        .Select(x => new ItemDurabilityInfoDto
                        {
                            ItemId = x.item.Id, Durability = x.loss
                        }).ToArray()
                ));
            }

            Room.Broadcast(new GameBriefingInfoAckMessage(true, false, briefing.GetData()));

            // Refresh the EXP bar after the result briefing so the result screen still sees the
            // old experience (the briefing carries the gained experience and the level up flag)
            foreach (var plr in TeamManager.PlayersPlaying)
            {
                var briefingPlayer = briefing.Players.First(x => x.AccountId == plr.Account.Id);
                if (briefingPlayer.ExperienceGained > 0)
                    plr.SendExperienceUpdate();
            }
        }

        protected internal virtual Team GetWinnerTeam()
        {
            var max = TeamManager.Values.Max(x => x.Score);
            var teams = TeamManager.Values.Where(x => x.Score == max).ToArray();

            // If team score is tied get team with highest player score
            if (teams.Length > 1)
            {
                var scores = new Dictionary<TeamId, uint>();
                foreach (var team in teams)
                {
                    var score = team.PlayersPlaying.Sum(x => x.Score.GetTotalScore());
                    scores.Add(team.Id, (uint)score);
                }

                max = scores.Values.Max();
                teams = TeamManager.Values.Where(x => scores[x.Id] == max).ToArray();
            }

            return teams[0];
        }

        protected abstract bool CanStartGame();

        protected abstract bool HasEnoughPlayers();

        protected internal virtual Briefing CreateBriefing()
        {
            return new Briefing();
        }

        protected abstract PlayerScore CreateScore(Player plr);

        protected internal virtual BriefingTeam[] CreateBriefingTeams()
        {
            return GetTeams().ToArray();

            IEnumerable<BriefingTeam> GetTeams()
            {
                foreach (var team in TeamManager.Values)
                    yield return CreateBriefingTeam(team);
            }
        }

        protected internal virtual BriefingTeam CreateBriefingTeam(Team team)
        {
            return new BriefingTeam(team.Id, team.Score);
        }

        protected abstract BriefingPlayer CreateBriefingPlayer(Player plr);

        protected abstract (uint baseGain, uint bonusGain) CalculateExperienceGained(Player plr);

        protected abstract (uint baseGain, uint bonusGain) CalculatePENGained(Player plr);

        /// <summary>
        /// Match PEN from the point_bonus.x7 rates of a mode:
        ///   base  = minutes * PointsPerMinute * (1 + score * ScoreFactor + players * PlayerCountFactor) * Multiplier
        ///   bonus = base * (level bonus % + best owned PEN Plus boost %) / 100
        /// Both are truncated. players = everyone still playing the match (spectators excluded).
        /// </summary>
        protected (uint baseGain, uint bonusGain) CalculatePENGained(Player plr, PENRateOptions rates)
        {
            if (rates == null)
                return (0, 0);

            var options = _gameOptions.PENRewards ?? new PENRewardOptions();
            var basePEN = CalculateBasePEN(
                plr.GetCurrentPlayTime().TotalMinutes,
                plr.Score.GetTotalScore(),
                TeamManager.PlayersPlaying.Count(),
                rates,
                options.Multiplier);
            if (basePEN <= 0)
                return (0, 0);

            var bonusPercent = GetLevelBonus(options, plr.Level)?.Percent ?? 0;
            if (options.EnableBoostItems)
                bonusPercent += GetPENBoostRate(plr);

            var bonusPEN = basePEN * bonusPercent / 100;
            return ((uint)basePEN, bonusPEN > 0 ? (uint)bonusPEN : 0);
        }

        public static double CalculateBasePEN(double minutes, uint score, int playerCount, PENRateOptions rates,
            float multiplier)
        {
            if (minutes <= 0)
                return 0;

            var factor = 1 + score * (double)rates.ScoreFactor + playerCount * (double)rates.PlayerCountFactor;
            var pen = minutes * rates.PointsPerMinute * factor * multiplier;
            return pen > uint.MaxValue ? uint.MaxValue : pen;
        }

        public static PENLevelBonusOptions GetLevelBonus(PENRewardOptions options, int level)
        {
            if (options == null || !options.EnableLevelBonus)
                return null;

            var tiers = options.LevelBonuses ?? PENRewardOptions.DefaultLevelBonuses;
            return tiers.FirstOrDefault(x => x != null && level >= x.MinLevel && level <= x.MaxLevel);
        }

        /// <summary>
        /// The best PEN Plus rate among the boost items the player owns. Boosts don't stack (assumed;
        /// the client has no boost slot, so owning a non-expired one counts as wearing it).
        /// </summary>
        public static float GetPENBoostRate(Player plr)
        {
            var best = 0f;
            foreach (var item in plr.Inventory)
            {
                if (item.ItemNumber.Category != ItemCategory.Boost || item.IsExpiredOrUsedUp())
                    continue;

                var rate = item.GetPENBoostRate();
                if (rate > best)
                    best = rate;
            }

            return best;
        }

        private int GetResultBonusFlags(Player plr)
        {
            var flags = 0;
            var options = _gameOptions.PENRewards;
            if (options.EnableBoostItems && GetPENBoostRate(plr) > 0)
                flags |= 2;

            var levelBonus = GetLevelBonus(options, plr.Level);
            if (levelBonus != null)
                flags |= levelBonus.ResultFlag;

            return flags;
        }

        private bool _CanStartGame()
        {
            var eventArgs = new CanStartGameHookEventArgs(this);
            s_preCanStartGameHook.Invoke(eventArgs);
            return eventArgs.Result ?? CanStartGame();
        }

        private bool _HasEnoughPlayers()
        {
            var eventArgs = new HasEnoughPlayersHookEventArgs(this);
            s_preHasEnoughPlayersHook.Invoke(eventArgs);
            return eventArgs.Result ?? HasEnoughPlayers();
        }

        private void OnPlayerJoining(object _, RoomPlayerEventArgs e)
        {
            e.Player.Score = CreateScore(e.Player);
        }

        private void OnPlayerLeft(object _, RoomPlayerEventArgs e)
        {
            if (StateMachine.GameState == GameState.Playing && !_HasEnoughPlayers())
                StateMachine.StartResult();
        }
    }
}
