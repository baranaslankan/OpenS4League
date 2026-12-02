using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Logging;
using Microsoft.EntityFrameworkCore;
using OpenS4L.Database;
using OpenS4L.Database.Game;

namespace OpenS4L.Server.Game.Services
{
    /// <summary>
    /// Players' collection book progress. Kept in <c>player_settings</c> (one row per book, setting
    /// <c>collectbook.KEY</c>): registrations and reward switches are rare player actions, so they are written
    /// straight away instead of going through the player save queue.
    /// </summary>
    public class CollectBookService
    {
        private readonly ILogger _logger;
        private readonly DatabaseService _databaseService;
        private readonly GameDataService _gameDataService;
        private readonly ConcurrentDictionary<ulong, Dictionary<uint, PlayerCollectBook>> _progress =
            new ConcurrentDictionary<ulong, Dictionary<uint, PlayerCollectBook>>();

        public CollectBookService(ILogger<CollectBookService> logger, DatabaseService databaseService,
            GameDataService gameDataService)
        {
            _logger = logger;
            _databaseService = databaseService;
            _gameDataService = gameDataService;
        }

        public IDictionary<uint, CollectBookInfo> Books => _gameDataService.CollectBooks;

        public async Task<Dictionary<uint, PlayerCollectBook>> GetProgress(Player plr)
        {
            var accountId = plr.Account.Id;
            if (_progress.TryGetValue(accountId, out var progress))
                return progress;

            progress = new Dictionary<uint, PlayerCollectBook>();
            try
            {
                using (var db = _databaseService.Open<GameContext>())
                {
                    var rows = await db.PlayerSettings
                        .Where(x => x.PlayerId == (int)accountId && x.Setting.StartsWith(CollectBook.SettingPrefix))
                        .ToListAsync();
                    foreach (var row in rows)
                    {
                        if (!uint.TryParse(row.Setting.Substring(CollectBook.SettingPrefix.Length), out var key))
                            continue;

                        var book = PlayerCollectBook.Deserialize(key, row.Value);
                        if (book != null)
                            progress[key] = book;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Unable to load collection book of {AccountId}", accountId);
            }

            progress = _progress.GetOrAdd(accountId, progress);
            plr.ActiveCollectBook = ActiveBook(progress);
            return progress;
        }

        public void Forget(Player plr)
        {
            if (plr?.Account != null)
                _progress.TryRemove(plr.Account.Id, out _);
        }

        public static uint ActiveBook(IDictionary<uint, PlayerCollectBook> progress)
        {
            return progress.Values.FirstOrDefault(x => x.State == CollectBookState.Active)?.Key ?? 0;
        }

        /// <summary>Writes the given books; books missing from the progress are deleted.</summary>
        public async Task Save(Player plr, IDictionary<uint, PlayerCollectBook> progress,
            IEnumerable<uint> keys)
        {
            var accountId = (int)plr.Account.Id;
            plr.ActiveCollectBook = ActiveBook(progress);
            try
            {
                using (var db = _databaseService.Open<GameContext>())
                {
                    foreach (var key in keys.Distinct())
                    {
                        var setting = CollectBook.SettingPrefix + key;
                        var row = await db.PlayerSettings
                            .FirstOrDefaultAsync(x => x.PlayerId == accountId && x.Setting == setting);
                        if (!progress.TryGetValue(key, out var book))
                        {
                            if (row != null)
                                db.PlayerSettings.Remove(row);
                            continue;
                        }

                        if (row == null)
                        {
                            db.PlayerSettings.Add(new PlayerSettingEntity
                            {
                                PlayerId = accountId,
                                Setting = setting,
                                Value = book.Serialize()
                            });
                        }
                        else
                        {
                            row.Value = book.Serialize();
                        }
                    }

                    await db.SaveChangesAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Unable to save collection book of {AccountId}", accountId);
            }
        }
    }
}
