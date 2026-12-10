using System.Diagnostics.CodeAnalysis;
using MongoDB.Driver;
using VelaShell.Market.Domain;
using VelaShell.Market.Infrastructure.Persistence;

namespace VelaShell.Market.Api.Services.Sales;

/// <summary>
/// 审核员对销售分成的管理:登记 / 吊销上报公钥、设分成比例、作废订单、插件一览。
///
/// 「谁、何时、为什么」写在被改的那个文档自己身上,另外每个动作留一条 <see cref="SalesAudit" /> 日志。
/// </summary>
public sealed class SalesAdminService(
    MarketDbContext db,
    ISalesLedgerStore ledger,
    ISalesQueryStore queries,
    TimeProvider time,
    ILogger<SalesAudit> audit)
{
    /// <summary>一个插件最多同时有几把可用的上报公钥。留出换钥的重叠期,又不至于越积越多没人管。</summary>
    public const int MaxActiveReporters = 4;

    /// <summary>公钥名字的最大长度。</summary>
    public const int MaxLabelLength = 64;

    /// <summary>原因、备注的最大长度。</summary>
    public const int MaxTextLength = 500;

    /// <summary>比例最远能约到几年后。约好的比例撤不掉,时间多打、打错一位的话,它会一直挂在那里。</summary>
    public const int MaxRateYearsAhead = 1;

    // 9999-12-31T23:59:59Z。误填成毫秒的也落在这之外。
    private const long MaxUnixSeconds = 253_402_300_799;

    // ---- 上报公钥 ----

    /// <summary>登记一把上报公钥。</summary>
    public async Task<SalesAdminResult<SalesReporter>> AddReporterAsync(
        string pluginId, string? label, string? publicKeyPem, string actor, CancellationToken cancellationToken)
    {
        label = label?.Trim();
        if (string.IsNullOrEmpty(label) || label.Length > MaxLabelLength)
        {
            return Fail<SalesReporter>(StatusCodes.Status400BadRequest, $"请填写公钥的名字,最多 {MaxLabelLength} 个字符。");
        }
        if (!ReporterKey.TryParsePem(publicKeyPem, out ReporterKey? key, out string? invalid))
        {
            return Fail<SalesReporter>(StatusCodes.Status400BadRequest, invalid);
        }
        if (!await ledger.PluginExistsAsync(pluginId, cancellationToken).ConfigureAwait(false))
        {
            return NoSuchPlugin<SalesReporter>();
        }
        // 登记成功的那一刻起对方就会开始报,而没有生效的比例时一条都收不进来(503,对方一直重试)。
        // 比例只增不删,所以在这里挡住一次就够了。
        IReadOnlyList<SalesRate> rates = await ledger.GetRatesAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (RateSchedule.Resolve(rates.Select(r => new RatePoint(r.EffectiveFrom, r.RateBps)), time.GetUtcNow().UtcDateTime) is null)
        {
            return Fail<SalesReporter>(StatusCodes.Status409Conflict,
                rates.Count == 0
                    ? "请先设分成比例;不分成就明确设成 0。没有比例的话,登记之后的上报会一直收不进来。"
                    : "分成比例还没有生效。请先设一条立即生效的;在那之前不分成就明确设成 0。没有生效的比例,登记之后的上报会一直收不进来。");
        }
        if (await ledger.FindReporterAsync(key.KeyId, cancellationToken).ConfigureAwait(false) is { } taken)
        {
            return AlreadyRegistered(taken, pluginId);
        }
        if (await CountActiveAsync(pluginId, cancellationToken).ConfigureAwait(false) >= MaxActiveReporters)
        {
            return TooManyReporters();
        }

        SalesReporter reporter = new()
        {
            Id = key.KeyId,
            PluginId = pluginId,
            PublicKeySpki = key.PublicKeySpki,
            Label = label,
            AddedAt = time.GetUtcNow().UtcDateTime,
            AddedBySubject = actor
        };
        // 从这里起不再理会取消:请求断在半路的话,下面那次复核与日志就都没有了。
        Exception? unconfirmed = null;
        try
        {
            await db.SalesReporters.InsertOneAsync(reporter, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (MongoWriteException ex) when (IsDuplicateKey(ex))
        {
            SalesReporter? first = await ledger.FindReporterAsync(key.KeyId, cancellationToken).ConfigureAwait(false);
            return first is null
                ? Fail<SalesReporter>(StatusCodes.Status409Conflict, "这把公钥正在被登记,请重试。")
                : AlreadyRegistered(first, pluginId);
        }
        catch (Exception ex) when (SalesLedgerUnavailableException.IsCause(ex))
        {
            // 没能确认写稳,不等于没写进去,所以照样要往下复核。
            unconfirmed = ex;
        }
        bool withdrawn;
        try
        {
            withdrawn = await WithdrawIfOverLimitAsync(reporter).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException)
        {
            audit.LogError(ex, "审核员 {Moderator} 给插件 {PluginId} 登记上报公钥 {KeyId} 之后没能复核数量,可用的公钥可能超过 {Max} 把,请核对。",
                actor, pluginId, reporter.Id, MaxActiveReporters);
            if (!SalesLedgerUnavailableException.IsCause(ex))
            {
                throw;
            }
            throw new SalesLedgerUnavailableException("登记公钥之后没能复核数量。", ex);
        }
        if (withdrawn)
        {
            return TooManyReporters();
        }
        if (unconfirmed is not null)
        {
            audit.LogError(unconfirmed, "审核员 {Moderator} 给插件 {PluginId} 登记上报公钥 {KeyId},没能确认写没写进去。", actor, pluginId, reporter.Id);
            throw new SalesLedgerUnavailableException("登记公钥没能确认落稳。", unconfirmed);
        }
        audit.LogWarning("审核员 {Moderator} 给插件 {PluginId} 登记了上报公钥 {KeyId}({Label})。", actor, pluginId, reporter.Id, label);
        return new(reporter);
    }

    /// <summary>吊销一把上报公钥。不可恢复,之后用它签的上报一律拒绝;以前记的账不受影响。</summary>
    public async Task<SalesAdminResult<SalesReporter>> RevokeReporterAsync(
        string pluginId, string keyId, string? reason, string actor, CancellationToken cancellationToken)
    {
        if (!IsReason(reason, out string? invalid))
        {
            return Fail<SalesReporter>(StatusCodes.Status400BadRequest, invalid);
        }
        string trimmed = reason.Trim();
        DateTime now = time.GetUtcNow().UtcDateTime;
        UpdateResult result = await db.SalesReporters.UpdateOneAsync(
            r => r.Id == keyId && r.PluginId == pluginId && r.Status == SalesReporterStatus.Active,
            Builders<SalesReporter>.Update
                                   .Set(r => r.Status, SalesReporterStatus.Revoked)
                                   .Set(r => r.RevokedAt, now)
                                   .Set(r => r.RevokedBySubject, actor)
                                   .Set(r => r.RevokeReason, trimmed),
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
        SalesReporter? reporter = await ledger.FindReporterAsync(keyId, CancellationToken.None).ConfigureAwait(false);
        if (reporter is null || !string.Equals(reporter.PluginId, pluginId, StringComparison.Ordinal))
        {
            return Fail<SalesReporter>(StatusCodes.Status404NotFound, "这个插件名下没有这把公钥。");
        }
        if (result.ModifiedCount == 0)
        {
            return Fail<SalesReporter>(StatusCodes.Status409Conflict, "这把公钥已经吊销过了。");
        }
        audit.LogWarning("审核员 {Moderator} 吊销了插件 {PluginId} 的上报公钥 {KeyId},原因:{Reason}", actor, pluginId, keyId, trimmed);
        return new(reporter);
    }

    // ---- 分成比例 ----

    /// <summary>新增一条分成比例。只增不改:设错了就再加一条更晚的。</summary>
    /// <param name="pluginId">插件 id。</param>
    /// <param name="rateBps">比例(万分之一),0–10000。</param>
    /// <param name="effectiveFrom">生效时间,unix 秒;不给就是立即。给了必须晚于现在(不许追溯),并且在一年以内。</param>
    /// <param name="note">备注,可空。</param>
    /// <param name="actor">操作人的身份主体。</param>
    /// <param name="cancellationToken">取消。</param>
    public async Task<SalesAdminResult<SalesRate>> AddRateAsync(
        string pluginId, int? rateBps, long? effectiveFrom, string? note, string actor, CancellationToken cancellationToken)
    {
        if (rateBps is not (>= 0 and <= SalesMath.MaxRateBps))
        {
            return Fail<SalesRate>(StatusCodes.Status400BadRequest, $"比例必填,是 0 到 {SalesMath.MaxRateBps} 的整数(万分之一)。");
        }
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note?.Length > MaxTextLength)
        {
            return Fail<SalesRate>(StatusCodes.Status400BadRequest, $"备注最多 {MaxTextLength} 个字符。");
        }
        DateTimeOffset now = time.GetUtcNow();
        if (!TryResolveEffectiveFrom(effectiveFrom, now, out DateTimeOffset from, out string? invalid))
        {
            return Fail<SalesRate>(StatusCodes.Status400BadRequest, invalid);
        }
        if (!await ledger.PluginExistsAsync(pluginId, cancellationToken).ConfigureAwait(false))
        {
            return NoSuchPlugin<SalesRate>();
        }

        SalesRate rate = new()
        {
            Id = SalesRate.MakeId(pluginId, from.ToUnixTimeSeconds()),
            PluginId = pluginId,
            RateBps = rateBps.Value,
            EffectiveFrom = from.UtcDateTime,
            SetAt = now.UtcDateTime,
            SetBySubject = actor,
            Note = note
        };
        try
        {
            await db.SalesRates.InsertOneAsync(rate, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (MongoWriteException ex) when (IsDuplicateKey(ex))
        {
            return Fail<SalesRate>(StatusCodes.Status409Conflict, "这一刻已经有一条比例了。已设的不能改,请换一个更晚的时间。");
        }
        audit.LogWarning("审核员 {Moderator} 把插件 {PluginId} 的分成比例设为 {RateBps}(万分之一),{EffectiveFrom:O} 起生效,备注:{Note}",
            actor, pluginId, rate.RateBps, rate.EffectiveFrom, note);
        return new(rate);
    }

    /// <summary>
    /// 定下生效时刻。收 unix 秒而不是时间文字:没写时区的时间文字会被当成服务器的本地时间,生效时刻就静默错开了。
    /// </summary>
    public static bool TryResolveEffectiveFrom(
        long? requested, DateTimeOffset now, out DateTimeOffset effectiveFrom, [NotNullWhen(false)] out string? error)
    {
        effectiveFrom = now;
        error = null;
        if (requested is not { } seconds)
        {
            return true;
        }
        if (seconds is <= 0 or > MaxUnixSeconds)
        {
            error = "生效时间是 unix 秒(不是毫秒)。";
            return false;
        }
        effectiveFrom = DateTimeOffset.FromUnixTimeSeconds(seconds);
        // 追溯会让已经按旧比例入账的订单,与「那一刻该用的比例」对不上。
        if (effectiveFrom <= now)
        {
            error = "生效时间必须晚于现在;要立即生效就不要填。";
            return false;
        }
        if (effectiveFrom > now.AddYears(MaxRateYearsAhead))
        {
            error = "生效时间最多约到一年后。";
            return false;
        }
        return true;
    }

    // ---- 订单 ----

    /// <summary>作废一张还没进结算单的订单(清掉冒名上报的单用)。不可恢复。</summary>
    public async Task<SalesAdminResult<SalesOrder>> VoidOrderAsync(
        string pluginId, string? orderRef, string? reason, string actor, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(orderRef))
        {
            return Fail<SalesOrder>(StatusCodes.Status400BadRequest, "必须填写订单号。");
        }
        if (!IsReason(reason, out string? invalid))
        {
            return Fail<SalesOrder>(StatusCodes.Status400BadRequest, invalid);
        }
        string orderId = SalesOrder.MakeId(pluginId, orderRef);
        string trimmed = reason.Trim();
        DateTime now = time.GetUtcNow().UtcDateTime;
        FilterDefinitionBuilder<SalesOrder> f = Builders<SalesOrder>.Filter;
        // 条件与写入在同一次原子更新里:与出结算单撞上时,要么先作废(那张单不收它),要么先进单(这里什么也不写)。
        UpdateResult result = await db.SalesOrders.UpdateOneAsync(
            f.And(
                f.Eq(o => o.Id, orderId),
                f.Eq(o => o.VoidedAt, null),
                f.Not(f.ElemMatch(o => o.Lines, l => l.StatementId != null))),
            Builders<SalesOrder>.Update
                                .Set(o => o.VoidedAt, now)
                                .Set(o => o.VoidedBySubject, actor)
                                .Set(o => o.VoidReason, trimmed),
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
        SalesOrder? order = await ledger.FindOrderAsync(orderId, CancellationToken.None).ConfigureAwait(false);
        if (order is null)
        {
            return Fail<SalesOrder>(StatusCodes.Status404NotFound, "这个插件没有这张订单。");
        }
        if (result.ModifiedCount == 0)
        {
            return Fail<SalesOrder>(StatusCodes.Status409Conflict,
                order.VoidedAt is null ? "这张订单已经进了结算单,不能作废。" : "这张订单已经作废过了。");
        }
        audit.LogWarning("审核员 {Moderator} 作废了插件 {PluginId} 的订单 {OrderRef}({GrossMinor} {Currency}),原因:{Reason}",
            actor, pluginId, order.OrderRef, order.GrossMinor, order.Currency, trimmed);
        return new(order);
    }

    // ---- 一览 ----

    /// <summary>登记过公钥或设过比例的插件,按插件 id 排。</summary>
    public async Task<IReadOnlyList<SalesPluginOverview>> ListPluginsAsync(CancellationToken cancellationToken)
    {
        // 两个集合都只随人工操作增长,整个取回来也没有多少。
        List<SalesRate> rates = await db.SalesRates.Find(_ => true).ToListAsync(cancellationToken).ConfigureAwait(false);
        List<SalesReporter> reporters = await db.SalesReporters.Find(_ => true).ToListAsync(cancellationToken).ConfigureAwait(false);
        List<string> ids = [.. rates.Select(r => r.PluginId).Union(reporters.Select(r => r.PluginId)).Order(StringComparer.Ordinal)];
        if (ids.Count == 0)
        {
            return [];
        }
        List<Plugin> found = await db.Plugins.Find(p => ids.Contains(p.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<string, Plugin> plugins = found.ToDictionary(p => p.Id, StringComparer.Ordinal);
        ILookup<string, SalesOpenTotals> open = (await queries.GetOpenTotalsAsync(ids, cancellationToken).ConfigureAwait(false))
            .ToLookup(t => t.PluginId, StringComparer.Ordinal);
        ILookup<string, RatePoint> points = rates.ToLookup(
            r => r.PluginId, r => new RatePoint(r.EffectiveFrom, r.RateBps), StringComparer.Ordinal);
        DateTime now = time.GetUtcNow().UtcDateTime;
        return
        [
            .. ids.Select(id => new SalesPluginOverview(
                id,
                plugins.GetValueOrDefault(id),
                RateSchedule.Resolve(points[id], now),
                RateSchedule.Next(points[id], now),
                reporters.Count(r => r.PluginId == id && r.Status == SalesReporterStatus.Active),
                reporters.Count(r => r.PluginId == id),
                [.. open[id]]))
        ];
    }

    // ---- 工具 ----

    private Task<long> CountActiveAsync(string pluginId, CancellationToken cancellationToken) =>
        db.SalesReporters.CountDocumentsAsync(
            r => r.PluginId == pluginId && r.Status == SalesReporterStatus.Active, cancellationToken: cancellationToken);

    // 登记之后的复核。先数再插挡不住两个人同时登记,所以插完再数一遍,超了就撤回自己这把:
    // 最坏是同时来的几把都撤回、重试一次,绝不会多出一把。返回撤没撤。
    private async Task<bool> WithdrawIfOverLimitAsync(SalesReporter mine)
    {
        // 这里不能只数「多数节点已确认」的:自己这把要是正没等到多数,就会漏数。
        long active = await db.SalesReporters.WithReadConcern(ReadConcern.Local).CountDocumentsAsync(
            r => r.PluginId == mine.PluginId && r.Status == SalesReporterStatus.Active, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        if (active <= MaxActiveReporters)
        {
            return false;
        }
        // 只按指纹删的话,别人抢先登记了同一把钥、而自己这次没写进去时,删掉的就是别人那条。
        await db.SalesReporters.DeleteOneAsync(
            r => r.Id == mine.Id && r.PluginId == mine.PluginId && r.AddedBySubject == mine.AddedBySubject && r.AddedAt == mine.AddedAt,
            CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    // 撞主键的同时还报了写关注错误的不算:已有的那一条也没落稳,不能当它存在。
    private static bool IsDuplicateKey(MongoWriteException ex) =>
        ex is { WriteError.Category: ServerErrorCategory.DuplicateKey, WriteConcernError: null };

    private static bool IsReason([NotNullWhen(true)] string? reason, [NotNullWhen(false)] out string? error)
    {
        error = string.IsNullOrWhiteSpace(reason) ? "必须填写原因。"
            : reason.Trim().Length > MaxTextLength ? $"原因最多 {MaxTextLength} 个字符。"
            : null;
        return error is null;
    }

    private static SalesAdminResult<SalesReporter> AlreadyRegistered(SalesReporter existing, string pluginId) =>
        Fail<SalesReporter>(StatusCodes.Status409Conflict,
            !string.Equals(existing.PluginId, pluginId, StringComparison.Ordinal)
                ? $"这把公钥已经登记在插件 {existing.PluginId} 名下。一把公钥只能给一个插件用,请换一把新的。"
                : existing.Status == SalesReporterStatus.Active
                    ? "这把公钥已经登记过了。"
                    : "这把公钥已经吊销,不能重新启用,请换一把新的。");

    private static SalesAdminResult<SalesReporter> TooManyReporters() =>
        Fail<SalesReporter>(StatusCodes.Status409Conflict, $"一个插件最多同时有 {MaxActiveReporters} 把可用的公钥,请先吊销不用的。");

    private static SalesAdminResult<T> NoSuchPlugin<T>() where T : class => Fail<T>(StatusCodes.Status404NotFound, "没有这个插件。");

    private static SalesAdminResult<T> Fail<T>(int statusCode, string error) where T : class => new(null, statusCode, error);
}

/// <summary>一次管理操作的结果。</summary>
/// <param name="Value">成功时改完之后的文档;失败为 null。</param>
/// <param name="StatusCode">HTTP 状态码。</param>
/// <param name="Error">失败时给人看的原因。</param>
public sealed record SalesAdminResult<T>(T? Value, int StatusCode = StatusCodes.Status200OK, string? Error = null) where T : class;

/// <summary>插件一览里的一行。</summary>
/// <param name="PluginId">插件 id。</param>
/// <param name="Plugin">插件条目;已经不在商店里了为 null。</param>
/// <param name="RateBps">现在的分成比例(万分之一);一条都没有生效为 null。</param>
/// <param name="NextRate">已经设好、还没生效的下一条比例;没有为 null。</param>
/// <param name="ActiveReporters">可用的上报公钥数。</param>
/// <param name="TotalReporters">登记过的上报公钥数(含已吊销)。</param>
/// <param name="Open">还没进结算单的合计,按币种分开。</param>
public sealed record SalesPluginOverview(
    string PluginId, Plugin? Plugin, int? RateBps, RatePoint? NextRate, int ActiveReporters, int TotalReporters, IReadOnlyList<SalesOpenTotals> Open);

/// <summary>销售分成管理操作的日志类目。只为把这些动作归到一个可单独调级别的 logger 下。</summary>
public sealed class SalesAudit;
