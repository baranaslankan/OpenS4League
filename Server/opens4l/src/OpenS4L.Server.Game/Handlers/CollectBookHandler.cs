using System;
using System.Linq;
using System.Threading.Tasks;
using Logging;
using OpenS4L.Network.Data.Game;
using OpenS4L.Network.Message.Game;
using OpenS4L.Server.Game.Services;
using ProudNet;

namespace OpenS4L.Server.Game.Handlers
{
    /// <summary>
    /// Collection book (S8 client, Collect_Book_* messages; see <see cref="CollectBook"/>).
    /// </summary>
    internal class CollectBookHandler
        : IHandle<CollectBookUpdateCheckReqMessage>, IHandle<CollectBookInventoryInfoReqMessage>,
          IHandle<CollectBookItemRegistReqMessage>, IHandle<CollectBookUseRewardReqMessage>
    {
        private readonly ILogger _logger;
        private readonly GameDataService _gameDataService;
        private readonly CollectBookService _collectBookService;

        public CollectBookHandler(ILogger<CollectBookHandler> logger, GameDataService gameDataService,
            CollectBookService collectBookService)
        {
            _logger = logger;
            _gameDataService = gameDataService;
            _collectBookService = collectBookService;
        }

        // Unk is the version of the client's cached book data. The client keeps its cache when the versions
        // match, otherwise it waits for the data (FUN_010a5af0 -> FUN_010a7200).
        public Task<bool> OnHandle(MessageContext context, CollectBookUpdateCheckReqMessage message)
        {
            var session = context.GetSession<Session>();
            var data = _gameDataService.CollectBookClientData;
            session.Send(new CollectBookUpdateCheckAckMessage { Unk = data.Version });
            if (message.Unk != data.Version)
            {
                session.Send(new CollectBookUpdateInfoAckMessage
                {
                    Unk1 = data.Data,
                    Unk2 = data.CompressedLength,
                    Unk3 = data.DecompressedLength,
                    Unk4 = data.Version
                });
            }

            return Task.FromResult(true);
        }

        [Inline]
        public async Task<bool> OnHandle(MessageContext context, CollectBookInventoryInfoReqMessage message)
        {
            var session = context.GetSession<Session>();
            var plr = session.Player;
            if (plr == null)
                return true;

            var progress = await _collectBookService.GetProgress(plr);
            var expired = CollectBook.Expire(progress, DateTimeOffset.Now);
            if (expired.Count > 0)
                await _collectBookService.Save(plr, progress, expired.Select(x => x.Key));

            SendAll(session, plr, progress);
            return true;
        }

        [Inline]
        public async Task<bool> OnHandle(MessageContext context, CollectBookItemRegistReqMessage message)
        {
            var session = context.GetSession<Session>();
            var plr = session.Player;
            if (plr == null)
                return true;

            var progress = await _collectBookService.GetProgress(plr);
            var changed = CollectBook.Register(_collectBookService.Books, progress,
                (item, color) => plr.Inventory.Any(x => x.ItemNumber == item && x.Color == color),
                message.Unk);

            if (changed.Count == 0)
            {
                _logger.Debug("Collection book register refused ({Count} items)", message.Unk?.Length ?? 0);
                return true;
            }

            await _collectBookService.Save(plr, progress, changed.Select(x => x.Key));
            foreach (var book in changed)
                session.Send(new CollectBookItemRegistAckMessage { Unk = CollectBook.ToDto(book) });

            return true;
        }

        // Unk is the book id of BookInfoDto (the book key here).
        [Inline]
        public async Task<bool> OnHandle(MessageContext context, CollectBookUseRewardReqMessage message)
        {
            var session = context.GetSession<Session>();
            var plr = session.Player;
            if (plr == null)
                return true;

            var progress = await _collectBookService.GetProgress(plr);
            var key = (uint)message.Unk;
            if (!CollectBook.UseReward(_collectBookService.Books, progress, key, DateTimeOffset.Now,
                    out var frozen))
            {
                _logger.Debug("Collection book reward {Key} refused", key);
                return true;
            }

            await _collectBookService.Save(plr, progress, frozen == null ? new[] { key } : new[] { key, frozen.Key });
            _logger.Information("Collection book reward {Key} started (frozen: {Frozen})", key, frozen?.Key);

            var info = _collectBookService.Books[key];
            session.Send(new CollectBookBookUseRewardAckMessage
            {
                Unk1 = (int)key,
                Unk2 = (int)(frozen?.Key ?? 0),
                Unk3 = info.Period,
                Unk5 = "",
                Unk6 = "",
                Unk7 = 0,
                Unk8 = ""
            });
            SendEffects(session, progress);

            plr.Room?.Broadcast(new RoomEnterPlayerInfoForCollectBookAckMessage
            {
                Unk1 = plr.Account.Id,
                Unk2 = (int)key
            });
            return true;
        }

        private void SendAll(Session session, Player plr, System.Collections.Generic.IDictionary<uint, PlayerCollectBook> progress)
        {
            session.Send(new CollectBookInventoryInfoAckMessage
            {
                Unk = progress.Values.Where(x => _collectBookService.Books.ContainsKey(x.Key))
                    .Select(CollectBook.ToDto).ToArray()
            });
            SendEffects(session, progress);
        }

        private void SendEffects(Session session, System.Collections.Generic.IDictionary<uint, PlayerCollectBook> progress)
        {
            var now = DateTimeOffset.Now;
            session.Send(new CollectBookInvenEffectInfoAckMessage
            {
                Unk = progress.Values
                    .Where(x => x.State == CollectBookState.Active || x.State == CollectBookState.Frozen)
                    .Select(x => CollectBook.ToEffectDto(
                        _collectBookService.Books.TryGetValue(x.Key, out var info) ? info : null, x, now))
                    .ToArray()
            });
        }
    }
}
