using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace TVTComment.Model.ChatCollectService
{
    sealed class PastNichanChatCollectService : IChatCollectService
    {
        private const int MaxRetries = 3;
        public string Name => "2ch過去ログ";
        public ChatCollectServiceEntry.IChatCollectServiceEntry ServiceEntry { get; }
        public bool CanPost => false;
        private readonly NichanUtils.INichanThreadSelector selector;
        private readonly Nichan.PastThreadRepository repository;
        private readonly TimeSpan interval;
        private readonly object sync = new object();
        private readonly SemaphoreSlim queryLock = new SemaphoreSlim(1);
        private readonly ReplayCursor cursor = new ReplayCursor();
        private CancellationTokenSource cancellation;
        private Task worker = Task.CompletedTask;
        private Task boardWorker = Task.CompletedTask;
        private Task cleanupTask = Task.CompletedTask;
        private List<Nichan.Thread> threads = new List<Nichan.Thread>();
        private readonly Dictionary<string, (Nichan.Thread Thread, DateTime ShownUntil, DateTime MatchedUntil)> playback = new();
        private ChannelInfo channel;
        private DateTime loadedUntil, retryAt, nextBoardTime;
        private int generation, retryCount;
        private bool loaded, disposed;
        private bool aggregateUnavailable;
        private string status = "再生時刻待ち";

        public PastNichanChatCollectService(
            ChatCollectServiceEntry.IChatCollectServiceEntry entry,
            NichanUtils.INichanThreadSelector selector,
            TimeSpan interval, Nichan.PastThreadRepository repository
        )
        {
            ServiceEntry = entry;
            this.selector = selector;
            this.interval = interval;
            this.repository = repository;
        }

        public string GetInformationText()
        {
            lock (sync)
                return status + (aggregateUnavailable ? "\nkako.5ch.ioにアクセスできません。一部のスレが見つからない可能性があります。" : "")
                    + "\n" + string.Join("\n", threads.Select(x => $"{x.Title} ({x.ResCount}) {x.Uri}"));
        }
        public IEnumerable<Chat> GetChats(ChannelInfo channel, EventInfo _, DateTime time) => GetChats(channel, time);
        public IEnumerable<Chat> GetChats(ChannelInfo channel, DateTime time)
        {
            lock (sync)
            {
                if (disposed)
                    return Array.Empty<Chat>();
                time = DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
                bool changed = this.channel == null || this.channel.NetworkId != channel.NetworkId || this.channel.ServiceId != channel.ServiceId;
                if (cursor.Observe(time, changed))
                {
                    generation++;
                    threads = new List<Nichan.Thread>();
                    playback.Clear();
                    loaded = false;
                    aggregateUnavailable = false;
                    retryCount = 0;
                    loadedUntil = retryAt = DateTime.MinValue;
                    nextBoardTime = time;
                    RenewCancellation();
                    worker = StartQuery(channel, time, time + interval);
                }
                else if (worker.IsCompleted && (loadedUntil == DateTime.MinValue || time >= loadedUntil - TimeSpan.FromSeconds(3)) && DateTime.UtcNow >= retryAt)
                {
                    // 取得が遅れた場合も、未検索の時間帯を飛ばさず続きから検索
                    var nextTime = loaded ? (time < loadedUntil ? time : loadedUntil) : cursor.DisplayedUntil.AddSeconds(1);
                    var endTime = (repository.AggregateLookupStarted ? time : nextTime) + interval;
                    worker = StartQuery(channel, nextTime, endTime);
                }
                else if (repository.AggregateLookupStarted && (!worker.IsCompleted || (retryCount > 0 && retryAt != DateTime.MaxValue))
                    && boardWorker.IsCompleted && time >= nextBoardTime - TimeSpan.FromSeconds(3))
                {
                    boardWorker = StartQuery(channel, nextBoardTime, nextBoardTime + interval, boardOnly: true);
                    nextBoardTime += interval;
                }
                this.channel = channel;
                if (time <= cursor.DisplayedUntil)
                    return Array.Empty<Chat>();
                var displayUntil = time < loadedUntil ? time : loadedUntil;
                var result = new List<Chat>();
                foreach (var res in GetReplies(time, displayUntil).OrderBy(r => r.Date))
                {
                    var body = new XElement(res.Text);
                    // DTDなしの解析でbrの子となった本文を保持するための内側からの改行変換
                    foreach (var br in body.Descendants("br").Reverse().ToArray())
                        br.ReplaceWith("\n", br.Nodes());
                    result.Add(new Chat(
                        res.Date.Value, body.Value, Chat.PositionType.Normal, Chat.SizeType.Normal,
                        Color.White, res.UserId, res.Number
                    ));
                }
                cursor.Advance(displayUntil);
                return result;
            }
        }
        private IEnumerable<Nichan.Res> GetReplies(DateTime time, DateTime confirmedUntil)
        {
            foreach (var (key, (thread, shownUntil, matchedUntil)) in playback.ToArray())
            {
                // 次の通常検索で見つからなくなったスレは、前の検索区間の末尾までの表示
                bool superseded = matchedUntil < loadedUntil;
                var until = superseded && matchedUntil < time ? matchedUntil : time;
                if (shownUntil < until)
                {
                    foreach (var res in thread.Res.Where(r => r.Number <= 1000 && r.Text != null && shownUntil < r.Date && r.Date <= until))
                        yield return res;
                    playback[key] = (thread, until, matchedUntil);
                }
                if (superseded && matchedUntil <= confirmedUntil && shownUntil <= confirmedUntil)
                    playback.Remove(key);
            }
        }
        private void RenewCancellation()
        {
            var previous = cancellation;
            cleanupTask = Task.WhenAll(cleanupTask, worker, boardWorker, previous?.CancelAsync() ?? Task.CompletedTask)
                .ContinueWith(t =>
                {
                    _ = t.Exception;
                    previous?.Dispose();
                }, TaskScheduler.Default);
            cancellation = new CancellationTokenSource();
        }
        private Task StartQuery(ChannelInfo channel, DateTime time, DateTime endTime, bool boardOnly = false)
        {
            var token = cancellation.Token;
            int version = generation;
            if (!boardOnly)
                status = "過去ログを取得中…";
            return Task.Run(async () =>
            {
                bool entered = false;
                try
                {
                    if (!boardOnly)
                    {
                        await queryLock.WaitAsync(token).ConfigureAwait(false);
                        entered = true;
                        repository.ResetError();
                    }
                    var at = new DateTimeOffset(time, TimeSpan.FromHours(9));
                    var selected = selector is NichanUtils.AutoPastNichanThreadSelector automatic
                        ? automatic.Get(channel, at, new DateTimeOffset(endTime, at.Offset), token, boardOnly)
                        : selector.Get(channel, at, token);
                    var urls = await selected.ToListAsync(token).ConfigureAwait(false);
                    var result = new List<Nichan.Thread>();
                    foreach (var url in urls.DistinctBy(x => Nichan.ThreadAddress.Parse(x).Identity))
                    {
                        var thread = await repository.GetAsync(url, token, !boardOnly).ConfigureAwait(false);
                        if (thread != null)
                            result.Add(thread);
                    }
                    token.ThrowIfCancellationRequested();
                    lock (sync)
                    {
                        if (version != generation || disposed)
                            return;
                        foreach (var thread in result)
                        {
                            var key = Nichan.ThreadAddress.Parse(thread.Uri.AbsoluteUri).Identity;
                            if (!playback.TryGetValue(key, out var old))
                                playback[key] = (thread, cursor.DisplayedUntil, endTime);
                            else if (old.MatchedUntil <= endTime)
                                playback[key] = (thread, old.ShownUntil, endTime);
                        }
                        if (boardOnly)
                            return;
                        if (nextBoardTime < endTime)
                            nextBoardTime = endTime;
                        if (result.Count == 0 && repository.AggregateIndexUnavailable)
                        {
                            RetryLater();
                            return;
                        }
                        threads = result;
                        loaded = true;
                        loadedUntil = endTime;
                        status = repository.LastError ?? (result.Count == 0 ? "対象の過去ログがありません" : "取得済");
                        aggregateUnavailable = repository.AggregateIndexUnavailable;
                        retryCount = 0;
                        retryAt = DateTime.UtcNow.AddSeconds(1);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                { }
                catch (Exception)
                {
                    lock (sync)
                        if (!boardOnly && version == generation && !disposed)
                            RetryLater();
                }
                finally
                {
                    if (entered)
                        queryLock.Release();
                }
            });
        }
        private void RetryLater()
        {
            aggregateUnavailable = repository.AggregateIndexUnavailable;
            if (retryCount >= MaxRetries)
            {
                status = $"過去ログを取得できませんでした。{MaxRetries}回の自動再試行を終了しました。シークまたはチャンネル変更で再開します。";
                retryAt = DateTime.MaxValue;
                return;
            }
            retryCount++;
            status = $"過去ログを取得できませんでした。30秒後に再試行します（{retryCount}/{MaxRetries}回目）。";
            retryAt = DateTime.UtcNow.AddSeconds(30);
        }
        public Task PostChat(BasicChatPostObject post) => throw new NotSupportedException();
        public void Dispose()
        {
            lock (sync)
            {
                if (disposed)
                    return;
                disposed = true;
                generation++;
                var previous = cancellation;
                _ = Task.WhenAll(cleanupTask, worker, boardWorker, previous?.CancelAsync() ?? Task.CompletedTask)
                    .ContinueWith(t =>
                    {
                        _ = t.Exception;
                        previous?.Dispose();
                        repository.Dispose();
                    }, TaskScheduler.Default);
            }
        }
    }

    // TVTestの停止・再開時に生じる小さな逆行は表示済み位置を戻さない
    internal sealed class ReplayCursor
    {
        private DateTime? observed;
        public DateTime DisplayedUntil { get; private set; }
        public bool Observe(DateTime time, bool channelChanged)
        {
            bool seek = channelChanged || !observed.HasValue || time < observed.Value.AddSeconds(-2) || time > observed.Value.AddSeconds(10);
            if (seek)
                DisplayedUntil = time.AddSeconds(-1);
            observed = time;
            return seek;
        }
        public void Advance(DateTime time)
        {
            if (time > DisplayedUntil)
                DisplayedUntil = time;
        }
    }
}
