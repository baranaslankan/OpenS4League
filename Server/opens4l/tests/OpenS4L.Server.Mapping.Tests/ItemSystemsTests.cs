using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using OpenS4L.Database;
using OpenS4L.Database.Auth;
using OpenS4L.Database.Game;
using OpenS4L.Network.Data.Game;
using OpenS4L.Network.Message.Game;
using OpenS4L.Server.Game;
using OpenS4L.Server.Game.Data;
using OpenS4L.Server.Game.Handlers;
using ProudNet;
using Xunit;
using Constants = OpenS4L.Common.Constants;

namespace OpenS4L.Server.Mapping.Tests
{
    /// <summary>Collection book, enchant and card drops. All XML here is synthetic, shaped like the real files.</summary>
    public class ItemSystemsTests
    {
        private readonly GameTestContext _ctx = new GameTestContext();

        private static readonly ItemNumber Hair = new ItemNumber(1000001u);
        private static readonly ItemNumber Shirt = new ItemNumber(1020001u);
        private static readonly ItemNumber Gloves = new ItemNumber(1040001u);

        private static XDocument BookDoc() => XDocument.Parse(@"<collect_book_info version=""20191010133218""><collect_list>
<collect_book key=""5000011"" type=""EQUIP"" grade=""NORMAL"" period_type=""DAYS"" period=""3"">
 <collect key=""1000001"" color=""0"" buycapsulekey=""0"" /><collect key=""1020001"" color=""1"" buycapsulekey=""4030148"" />
 <collect key=""0"" color=""0"" buycapsulekey=""0"" /><collect key=""0"" color=""0"" buycapsulekey=""0"" />
 <collect key=""0"" color=""0"" buycapsulekey=""0"" /><collect key=""0"" color=""0"" buycapsulekey=""0"" />
 <reward effect_id=""1999800003"" reward_type=""EFFECT"" /><reward effect_id=""4000000001"" reward_type=""NAMETAGS"" />
 <reward effect_id=""0"" reward_type=""NONE"" /><reward effect_id=""0"" reward_type=""NONE"" /><reward effect_id=""0"" reward_type=""NONE"" />
</collect_book>
<collect_book key=""5000012"" type=""EQUIP"" grade=""UNIQUE"" period_type=""DAYS"" period=""7"">
 <collect key=""1000001"" color=""0"" buycapsulekey=""0"" />
 <reward effect_id=""1999800003"" reward_type=""EFFECT"" />
</collect_book></collect_list></collect_book_info>");

        [Fact]
        public void CollectBook_Parse_readsSlotsRewardsAndPeriod()
        {
            var (version, books) = CollectBook.Parse(BookDoc());

            Assert.Equal("20191010133218", version);
            Assert.Equal(2, books.Count);
            var book = books[0];
            Assert.Equal(5000011u, book.Key);
            Assert.Equal(TimeSpan.FromDays(3), book.Duration);
            Assert.Equal(new[] { 0, 1 }, book.UsedSlots);
            Assert.Equal(1, book.Collect[1].Color);
            Assert.Equal(4030148u, book.Collect[1].BuyCapsule);
            Assert.Equal(4000000001u, book.Rewards[1].EffectId);
            Assert.Equal("NONE", books[1].Rewards[4].Type); // missing reward slots are padded
        }

        [Fact]
        public void CollectBook_BuildClientData_hasTheClientLayout()
        {
            var (_, books) = CollectBook.Parse(BookDoc());
            var data = CollectBook.BuildClientData(books.Take(1).ToList());

            using (var r = new BinaryReader(new MemoryStream(data)))
            {
                Assert.Equal(1, r.ReadInt32());
                Assert.Equal(5000011u, r.ReadUInt32());
                Assert.Equal("EQUIP", ReadProudString(r));
                Assert.Equal("NORMAL", ReadProudString(r));
                Assert.Equal("DAYS", ReadProudString(r));
                Assert.Equal(3, r.ReadInt16());
                Assert.Equal(1000001u, r.ReadUInt32());
                Assert.Equal(0u, r.ReadUInt32());
                Assert.Equal(0, r.ReadByte());
                Assert.Equal(1020001u, r.ReadUInt32());
                Assert.Equal(4030148u, r.ReadUInt32());
                Assert.Equal(1, r.ReadByte());
                for (var i = 2; i < 6; ++i)
                {
                    r.ReadUInt32();
                    r.ReadUInt32();
                    r.ReadByte();
                }

                Assert.Equal("EFFECT", ReadProudString(r));
                Assert.Equal(1999800003u, r.ReadUInt32());
                Assert.Equal("NAMETAGS", ReadProudString(r));
                Assert.Equal(4000000001u, r.ReadUInt32());
                for (var i = 2; i < 5; ++i)
                {
                    Assert.Equal("NONE", ReadProudString(r));
                    r.ReadUInt32();
                }

                Assert.Equal(r.BaseStream.Length, r.BaseStream.Position);
            }
        }

        private static string ReadProudString(BinaryReader r)
        {
            // ProudNet string: byte 1 (ansi), scalar length, bytes
            var type = r.ReadByte();
            Assert.Equal(1, type);
            var prefix = r.ReadByte();
            int length = prefix switch { 1 => r.ReadByte(), 2 => r.ReadInt16(), _ => r.ReadInt32() };
            return System.Text.Encoding.ASCII.GetString(r.ReadBytes(length));
        }

        [Fact]
        public void CollectBook_register_needsOwnedItemInTheBookColour_andCompletes()
        {
            var (_, list) = CollectBook.Parse(BookDoc());
            var books = list.ToDictionary(x => x.Key);
            var progress = new Dictionary<uint, PlayerCollectBook>();
            var owned = new HashSet<(uint, byte)> { (1000001, 0), (1020001, 0) };
            bool Owns(uint item, byte color) => owned.Contains((item, color));

            // the shirt is owned in the wrong colour
            var changed = CollectBook.Register(books, progress, Owns, new[]
            {
                new BookItemDto { Unk1 = 5000011, Unk2 = 1000001, Unk3 = 0 },
                new BookItemDto { Unk1 = 5000011, Unk2 = 1020001, Unk3 = 1 }
            });
            var book = Assert.Single(changed);
            Assert.Equal(CollectBookState.Collecting, book.State);
            Assert.Equal(new uint[] { 1000001, 0, 0, 0, 0, 0 }, book.Registered);

            owned.Add((1020001, 1));
            CollectBook.Register(books, progress, Owns, new[] { new BookItemDto { Unk1 = 5000011, Unk2 = 1020001, Unk3 = 1 } });
            Assert.Equal(CollectBookState.Completed, progress[5000011].State);

            var dto = CollectBook.ToDto(progress[5000011]);
            Assert.Equal(5000011, dto.Unk2);
            Assert.Equal((int)CollectBookState.Completed, dto.Unk3);
            Assert.Equal(1020001, dto.Unk4[1]);
        }

        [Fact]
        public void CollectBook_useReward_freezesTheRunningOne_andExpires()
        {
            var (_, list) = CollectBook.Parse(BookDoc());
            var books = list.ToDictionary(x => x.Key);
            var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
            var progress = new Dictionary<uint, PlayerCollectBook>
            {
                [5000011] = new PlayerCollectBook { Key = 5000011, State = CollectBookState.Completed },
                [5000012] = new PlayerCollectBook { Key = 5000012, State = CollectBookState.Completed },
            };

            Assert.False(CollectBook.UseReward(books, progress, 1234, now, out _));
            Assert.True(CollectBook.UseReward(books, progress, 5000011, now, out var frozen));
            Assert.Null(frozen);
            Assert.Equal(now + TimeSpan.FromDays(3), progress[5000011].Expires);

            var later = now + TimeSpan.FromDays(1);
            Assert.True(CollectBook.UseReward(books, progress, 5000012, later, out frozen));
            Assert.Equal(5000011u, frozen.Key);
            Assert.Equal(CollectBookState.Frozen, frozen.State);
            Assert.Equal(TimeSpan.FromDays(2), frozen.Remaining);
            Assert.Equal(5000012u, OpenS4L.Server.Game.Services.CollectBookService.ActiveBook(progress));

            // back to the frozen one: it continues with its remaining time
            Assert.True(CollectBook.UseReward(books, progress, 5000011, later, out frozen));
            Assert.Equal(later + TimeSpan.FromDays(2), progress[5000011].Expires);

            var expired = CollectBook.Expire(progress, later + TimeSpan.FromDays(10));
            Assert.Equal(2, expired.Count);
            Assert.Empty(progress);
        }

        [Fact]
        public void PlayerCollectBook_roundTrips()
        {
            var book = new PlayerCollectBook
            {
                Key = 5000011, State = CollectBookState.Frozen, Registered = new uint[] { 1, 2, 0, 0, 0, 0 },
                Expires = DateTimeOffset.FromUnixTimeSeconds(1800000000), Remaining = TimeSpan.FromHours(5)
            };

            var copy = PlayerCollectBook.Deserialize(5000011, book.Serialize());

            Assert.Equal(book.State, copy.State);
            Assert.Equal(book.Registered, copy.Registered);
            Assert.Equal(book.Expires, copy.Expires);
            Assert.Equal(book.Remaining, copy.Remaining);
            Assert.True(book.Serialize().Length <= 512);
        }

        [Fact]
        public async Task CollectBook_handlers_registerAndPersist()
        {
            var (plr, channel) = await LoginAsync(9501);
            var gds = _ctx.GameData;
            GameFixtures.SeedShopItem(gds, Hair);
            var (_, list) = CollectBook.Parse(BookDoc());
            gds.CollectBooks = list.ToDictionary(x => x.Key);
            plr.Inventory.CreateFromShop(Hair);
            channel.ClearOutbound();

            var handler = _ctx.Get<CollectBookHandler>();
            await handler.OnHandle(new MessageContext { Session = plr.Session }, new CollectBookItemRegistReqMessage
            {
                Unk = new[] { new BookItemDto { Unk1 = 5000012, Unk2 = (int)Hair.Id, Unk3 = 0 } }
            });
            var ack = Assert.Single(Messages(channel).OfType<CollectBookItemRegistAckMessage>());
            Assert.Equal((int)CollectBookState.Completed, ack.Unk.Unk3);

            await handler.OnHandle(new MessageContext { Session = plr.Session }, new CollectBookUseRewardReqMessage { Unk = 5000012 });
            Assert.Single(Messages(channel).OfType<CollectBookBookUseRewardAckMessage>());
            Assert.Equal(5000012u, plr.ActiveCollectBook);

            using (var db = _ctx.Get<GameContext>())
            {
                var row = Assert.Single(db.PlayerSettings.Where(x => x.PlayerId == 9501));
                Assert.Equal("collectbook.5000012", row.Setting);
                Assert.StartsWith("4|", row.Value);
            }

            Assert.Contains(plr.Inventory, x => x.ItemNumber == Hair); // registering keeps the item
        }

        private static XDocument EnchantDoc() => XDocument.Parse(@"<enchant_data>
 <enchant_config><data mastery_per_min=""20"" bonus_prob=""500000"" prob_unit=""10000000"" notice_enchant_cnt=""15"" /></enchant_config>
 <mastery_need_table>
  <mastery_need item_type=""weapon"" enchant_cnt=""1"" durability=""168"" period=""168""/>
  <mastery_need item_type=""costume"" enchant_cnt=""1"" durability=""168"" period=""168""/>
  <mastery_need item_type=""costume"" enchant_cnt=""2"" durability=""168"" period=""168""/>
 </mastery_need_table>
 <enchant_price_table>
  <enchant_price item_type=""costume"" enchant_cnt=""1"" enchant_price=""200""/>
  <enchant_price item_type=""costume"" enchant_cnt=""2"" enchant_price=""200""/>
 </enchant_price_table>
 <enchant_reset_prob_table>
  <enchant_reset_prob enchant_cnt=""1"" durability=""0"" period=""0""/>
  <enchant_reset_prob enchant_cnt=""2"" durability=""10000000"" period=""10000000""/>
 </enchant_reset_prob_table></enchant_data>");

        private static XDocument EffectDoc() => XDocument.Parse(@"<effect_list>
 <item_effect effect_id=""3104345001"" main_type=""3"" upper_category=""1"" lower_category=""4"" effect_level=""1"" select_prob=""1000"" />
 <item_effect effect_id=""3104345002"" main_type=""3"" upper_category=""1"" lower_category=""4"" effect_level=""2"" select_prob=""600"" />
 <item_effect effect_id=""3104345003"" main_type=""3"" upper_category=""1"" lower_category=""4"" effect_level=""3"" select_prob=""600"" />
 <item_effect effect_id=""3102311001"" main_type=""3"" upper_category=""1"" lower_category=""2"" effect_level=""1"" select_prob=""1000"" />
 <item_effect effect_id=""1104300001"" main_type=""1"" upper_category=""1"" lower_category=""4"" effect_level=""1"" select_prob=""1000"" />
</effect_list>");

        [Fact]
        public void EnchantData_Parse_readsTablesAndOnlyEnchantEffects()
        {
            var data = EnchantData.Parse(EnchantDoc(), EffectDoc());

            Assert.Equal(20, data.MasteryPerMinute);
            Assert.Equal(168, data.MasteryNeed[(false, 1)]);
            Assert.Equal(200, data.Price[(false, 2)]);
            Assert.Equal(10000000, data.ResetProb[2]);
            Assert.Equal(4, data.Effects.Count);
            Assert.Equal(3104345000u, data.Effects[1].Family);
        }

        [Fact]
        public void Enchant_Roll_addsANewFamilyOrLevelsOne()
        {
            var data = EnchantData.Parse(EnchantDoc(), EffectDoc());
            var pool = data.Effects.Where(x => x.Lower == 4).ToList();

            var first = Enchant.Roll(pool, new uint[0], 1, new Random(1));
            Assert.Equal((0u, 3104345001u), first);

            var next = Enchant.Roll(pool, new uint[] { 3104345001 }, 1, new Random(1));
            Assert.Equal((3104345001u, 3104345002u), next);

            var jackpot = Enchant.Roll(pool, new uint[] { 3104345001 }, 2, new Random(1));
            Assert.Equal((3104345001u, 3104345003u), jackpot);

            Assert.Null(Enchant.Roll(pool, new uint[] { 3104345003 }, 1, new Random(1)));
        }

        [Fact]
        public async Task Enchant_apply_needsFullMastery_paysPEN_andResets()
        {
            var (plr, channel) = await LoginAsync(9502);
            var gds = _ctx.GameData;
            GameFixtures.SeedShopItem(gds, Gloves);
            gds.Enchant = EnchantData.Parse(EnchantDoc(), EffectDoc());
            var gloves = plr.Inventory.CreateFromShop(Gloves);
            plr.PEN = 1000;

            var notReady = Enchant.Apply(plr, gloves, null, gds.Enchant, gds, new Random(1));
            Assert.Equal(Enchant.ResultNotReady, notReady.Result);

            Assert.True(Enchant.AddMastery(gds.Enchant, gloves, 100, 1));
            Assert.Equal(168u, gloves.EnchantMP); // capped at the need

            var success = Enchant.Apply(plr, gloves, null, gds.Enchant, gds, new Random(1));
            Assert.True(success.Result == Enchant.ResultSuccess || success.Result == Enchant.ResultJackpot);
            Assert.Contains(success.Effect, gloves.Effects);
            Assert.Equal(1u, gloves.EnchantLevel);
            Assert.Equal(0u, gloves.EnchantMP);
            Assert.Equal(800u, plr.PEN);

            // step 2 resets for sure (reset chance 100%)
            Enchant.AddMastery(gds.Enchant, gloves, 100, 1);
            var reset = Enchant.Apply(plr, gloves, null, gds.Enchant, gds, new Random(1));
            Assert.Equal(Enchant.ResultReset, reset.Result);
            Assert.Equal(0u, gloves.EnchantLevel);
            Assert.DoesNotContain(gloves.Effects, x => x / 1000000000 == 3);
            Assert.Equal(600u, plr.PEN);
        }

        [Fact]
        public async Task Enchant_resetInsurance_keepsTheEffects()
        {
            var (plr, _) = await LoginAsync(9503);
            var gds = _ctx.GameData;
            GameFixtures.SeedShopItem(gds, Gloves);
            GameFixtures.SeedShopItem(gds, Enchant.ResetInsurance, GameFixtures.SeedUnitPriceGroup(gds));
            gds.Enchant = EnchantData.Parse(EnchantDoc(), EffectDoc());
            var gloves = plr.Inventory.CreateFromShop(Gloves);
            gloves.EnchantLevel = 1;
            gloves.Effects.Add(3104345001);
            gloves.EnchantMP = 168;
            plr.PEN = 1000;
            var insurance = plr.Inventory.CreateFromShop(Enchant.ResetInsurance, ItemPeriodType.Units, 1);

            var outcome = Enchant.Apply(plr, gloves, insurance, gds.Enchant, gds, new Random(1));

            Assert.Equal(Enchant.ResultInsured, outcome.Result);
            Assert.Contains(3104345001u, gloves.Effects);
            Assert.Equal(1u, gloves.EnchantLevel);
            Assert.DoesNotContain(plr.Inventory, x => x.ItemNumber == Enchant.ResetInsurance);
        }

        [Fact]
        public void CardDrop_needsTimeAndPlayers_andScales()
        {
            var season = new CardSeason
            {
                Cards = { new ItemNumber(8020001u), new ItemNumber(8020002u) },
                PlayProb = { 0, 100 },
                TryProb = { 100, 100 }
            };

            Assert.Null(CardSystem.RollDrop(season, 200, 12, new Random(1))); // under 240 s
            Assert.Null(CardSystem.RollDrop(season, 600, 5, new Random(1))); // under 6 players
            Assert.Equal(8020002u, CardSystem.RollDrop(season, 600, 12, new Random(1))?.Id); // 100%

            var random = new Random(7);
            var drops = Enumerable.Range(0, 2000).Count(_ => CardSystem.RollDrop(season, 300, 6, random) != null);
            Assert.InRange(drops, 350, 650); // 0.5 x 0.5
        }

        private static IEnumerable<object> Messages(FakeSocketChannel channel)
        {
            return channel.Outbound.Select(o => o.GetType().GetProperty("Message")?.GetValue(o));
        }

        private async Task<(Player, FakeSocketChannel)> LoginAsync(uint accountId)
        {
            var cache = (Foundatio.Caching.InMemoryCacheClient)_ctx.Get<Foundatio.Caching.ICacheClient>();
            await cache.SetAsync<string>(Constants.Cache.SessionKey(accountId), "sid-" + accountId);
            using (var auth = _ctx.Get<AuthContext>())
            {
                auth.Accounts.Add(new AccountEntity { Id = (int)accountId, Username = "i" + accountId, Nickname = "itm" + accountId });
                await auth.SaveChangesAsync();
            }

            using (var db = _ctx.Get<GameContext>())
            {
                db.Players.Add(new PlayerEntity { Id = (int)accountId });
                await db.SaveChangesAsync();
            }

            var (session, channel) = _ctx.CreateSession(accountId);
            await _ctx.Get<AuthenticationHandler>().OnHandle(new MessageContext { Session = session }, new LoginRequestReqMessage
            {
                AccountId = accountId, SessionId = "sid-" + accountId, Version = new Version(1, 0, 0, 0)
            });
            return (session.Player, channel);
        }
    }
}
