using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using VelaShell.Market.Api.Services.Sales;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary>接收一次上报的全部规则,逐个返回码。账本是假的,全部离线。</summary>
[TestClass]
public class SalesReportServiceTests
{
    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    // ---- 200:入账 ----

    [TestMethod]
    public async Task Sale_IsRecorded()
    {
        using SalesReportRig rig = new();
        rig.Ledger.SetRate(1_234, rig.Now.UtcDateTime.AddDays(-1));

        SalesReportResult result = await rig.SendAsync(TestReporter.Paid(amountMinor: 19_900), Ct);

        AssertAccepted(SalesReportCode.Recorded, result);
        Assert.AreEqual(new SalesReceipt("sale", 1_234, 2_456, rig.Now.UtcDateTime), result.Receipt);

        SalesOrder order = rig.Ledger.Order();
        Assert.AreEqual("example.sample-plugin:order-1", order.Id);
        Assert.AreEqual(TestReporter.PluginId, order.PluginId);
        Assert.AreEqual("order-1", order.OrderRef);
        Assert.AreEqual("CNY", order.Currency);
        Assert.AreEqual(19_900, order.GrossMinor);
        Assert.AreEqual(1_234, order.RateBps);
        Assert.AreEqual(2_456, order.CommissionMinor);
        Assert.AreEqual(0, order.RefundedMinor);
        Assert.AreEqual(0, order.RefundedCommissionMinor);
        Assert.AreEqual("pro-yearly", order.Sku);
        Assert.AreEqual(rig.Now.UtcDateTime, order.CreatedAt);
        Assert.AreEqual(DateTimeKind.Utc, order.CreatedAt.Kind);
        Assert.IsNull(order.VoidedAt);

        SalesLine line = Assert.ContainsSingle(order.Lines);
        Assert.AreEqual("sale", line.Key);
        Assert.AreEqual(SalesLineKind.Sale, line.Kind);
        Assert.AreEqual(19_900, line.AmountMinor);
        Assert.AreEqual(2_456, line.CommissionMinor);
        Assert.AreEqual(rig.Now.UtcDateTime, line.PostedAt);
        Assert.AreEqual(new DateTime(2025, 10, 9, 8, 53, 20, DateTimeKind.Utc), line.OccurredAt);
        Assert.AreEqual(DateTimeKind.Utc, line.OccurredAt.Kind);
        Assert.AreEqual(rig.Reporter.Key.KeyId, line.KeyId);
        Assert.AreEqual("order-1:paid", line.EventId);
        Assert.IsNull(line.StatementId);
    }

    [TestMethod]
    public async Task Sale_WithoutARate_IsRecordedWithZeroCommission()
    {
        using SalesReportRig rig = new();

        SalesReportResult result = await rig.SendAsync(TestReporter.Paid(sku: null), Ct);

        AssertAccepted(SalesReportCode.Recorded, result);
        Assert.AreEqual(0, result.Receipt!.CommissionMinor);
        Assert.IsNull(rig.Ledger.Order().Sku);
    }

    /// <summary>比例按市场收到的时刻取,不按上报方说的时间(请求体里的 occurredAt 在 2025 年)。</summary>
    [TestMethod]
    public async Task Sale_UsesTheRateInForceWhenTheMarketReceivedIt()
    {
        using SalesReportRig rig = new();
        DateTime now = rig.Now.UtcDateTime;
        rig.Ledger.SetRate(1_111, new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        rig.Ledger.SetRate(2_345, now.AddDays(-1));
        rig.Ledger.SetRate(8_765, now.AddDays(1));

        Assert.AreEqual(2_345, (await rig.SendAsync(TestReporter.Paid(), Ct)).Receipt!.RateBps);
    }

    /// <summary>没有生效的比例(一条都没有,或只约了将来的):不许按 0 入账,停收、让对方重试,并留下日志。补上之后原样重发就通。</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Sale_WithoutAnEffectiveRate_IsNotBooked(bool upcoming)
    {
        SalesLogCapture<SalesReportService> log = new();
        using SalesReportRig rig = new() { Logger = log };
        rig.Ledger.Rates.Clear();
        if (upcoming)
        {
            rig.Ledger.SetRate(1_000, rig.Now.UtcDateTime.AddSeconds(1));
        }
        byte[] body = TestReporter.Paid();

        SalesReportResult refused = await rig.SendAsync(body, Ct);

        Assert.AreEqual((SalesReportCode.LedgerBusy, 503, true), (refused.Code, refused.StatusCode, refused.Retryable));
        Assert.AreEqual(0, rig.Ledger.OrderCount);
        StringAssert.Contains(log.Text, "no effective rate");
        StringAssert.Contains(log.Text, TestReporter.PluginId);

        rig.Ledger.SetRate(1_500, rig.Now.UtcDateTime.AddSeconds(-1));
        Assert.AreEqual(1_500, (await rig.SendAsync(body, Ct)).Receipt!.RateBps);
    }

    /// <summary>库里的时间只到毫秒。入账前不截的话,首次应答与之后「重复」读回来的会差零点几毫秒。</summary>
    [TestMethod]
    public async Task Sale_PostedAtIsWholeMilliseconds()
    {
        using SalesReportRig rig = new();
        rig.Now = rig.Now.AddTicks(4_567);

        SalesReportResult result = await rig.SendAsync(TestReporter.Paid(), Ct);

        Assert.AreEqual(rig.Now.UtcDateTime.AddTicks(-4_567), result.Receipt!.PostedAt);
        Assert.AreEqual(result.Receipt.PostedAt, rig.Ledger.Order().Lines[0].PostedAt);
    }

    [TestMethod]
    public async Task Refund_IsRecorded_WithTheRateSnapshotOfTheOrder()
    {
        using SalesReportRig rig = new();
        rig.Ledger.SetRate(1_234, rig.Now.UtcDateTime.AddDays(-1));
        await rig.SendAsync(TestReporter.Paid(amountMinor: 10_000), Ct);
        // 之后改了比例:退的仍是当初按旧比例分出去的那一份。
        rig.Ledger.SetRate(4_321, rig.Now.UtcDateTime.AddHours(1));
        rig.Now = rig.Now.AddHours(2);

        SalesReportResult result = await rig.SendAsync(TestReporter.Refunded("refund-1", 4_000), Ct);

        AssertAccepted(SalesReportCode.Recorded, result);
        Assert.AreEqual(new SalesReceipt("refund:refund-1", 1_234, -494, rig.Now.UtcDateTime), result.Receipt);
        SalesOrder order = rig.Ledger.Order();
        Assert.AreEqual(4_000, order.RefundedMinor);
        Assert.AreEqual(494, order.RefundedCommissionMinor);
        Assert.HasCount(2, order.Lines);
        SalesLine line = order.Lines[1];
        Assert.AreEqual("refund:refund-1", line.Key);
        Assert.AreEqual(SalesLineKind.Refund, line.Kind);
        Assert.AreEqual(-4_000, line.AmountMinor);
        Assert.AreEqual(-494, line.CommissionMinor);
        Assert.AreEqual(rig.Now.UtcDateTime, line.PostedAt);
    }

    [TestMethod]
    public async Task Refund_UpToTheFullAmount_IsRecorded()
    {
        using SalesReportRig rig = new();
        rig.Ledger.SetRate(3_333, rig.Now.UtcDateTime.AddDays(-1));
        await rig.SendAsync(TestReporter.Paid(amountMinor: 100), Ct);

        AssertAccepted(SalesReportCode.Recorded, await rig.SendAsync(TestReporter.Refunded("refund-1", 33), Ct));
        AssertAccepted(SalesReportCode.Recorded, await rig.SendAsync(TestReporter.Refunded("refund-2", 67), Ct));

        SalesOrder order = rig.Ledger.Order();
        Assert.AreEqual(order.GrossMinor, order.RefundedMinor);
        Assert.AreEqual(order.CommissionMinor, order.RefundedCommissionMinor);
    }

    // ---- 200:重复 ----

    [TestMethod]
    public async Task Sale_Again_IsDuplicate_AndReturnsTheFirstReceipt()
    {
        using SalesReportRig rig = new();
        rig.Ledger.SetRate(1_234, rig.Now.UtcDateTime.AddDays(-1));
        SalesReportResult first = await rig.SendAsync(TestReporter.Paid(), Ct);
        rig.Ledger.SetRate(8_765, rig.Now.UtcDateTime.AddMinutes(1));
        rig.Now = rig.Now.AddHours(1);

        SalesReportResult second = await rig.SendAsync(TestReporter.Paid(), Ct);

        AssertAccepted(SalesReportCode.Duplicate, second);
        Assert.AreEqual(first.Receipt, second.Receipt);
        Assert.HasCount(1, rig.Ledger.Order().Lines);
        Assert.AreEqual(1, rig.Ledger.OrderCount);
    }

    /// <summary>编号与金额相同就是同一笔:事件号、商品编号这些不作判重依据。</summary>
    [TestMethod]
    public async Task Sale_Again_WithAnotherSku_IsStillDuplicate()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(sku: "a"), Ct);

        AssertAccepted(SalesReportCode.Duplicate, await rig.SendAsync(TestReporter.Paid(sku: "b"), Ct));
        Assert.AreEqual("a", rig.Ledger.Order().Sku, "重复上报一个字段都不许改");
    }

    [TestMethod]
    public async Task Refund_Again_IsDuplicate_AndReturnsTheFirstReceipt()
    {
        using SalesReportRig rig = new();
        rig.Ledger.SetRate(1_234, rig.Now.UtcDateTime.AddDays(-1));
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);
        // 退满的那一笔:重发必须是「重复」,不能变成「超退」。
        SalesReportResult first = await rig.SendAsync(TestReporter.Refunded("refund-1", 1_000), Ct);
        rig.Now = rig.Now.AddHours(1);

        SalesReportResult second = await rig.SendAsync(TestReporter.Refunded("refund-1", 1_000), Ct);

        AssertAccepted(SalesReportCode.Duplicate, second);
        Assert.AreEqual(first.Receipt, second.Receipt);
        Assert.HasCount(2, rig.Ledger.Order().Lines);
        Assert.AreEqual(1_000, rig.Ledger.Order().RefundedMinor);
    }

    // ---- 400 ----

    [TestMethod]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1,"email":"a@b.c"}""", DisplayName = "未知字段")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1,"customer":{"name":"x"}}""", DisplayName = "未知的嵌套字段")]
    [DataRow("""{"EventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "字段名大小写不对")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"amountMinor":2,"currency":"CNY","occurredAt":1}""", DisplayName = "字段重复")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":"1","currency":"CNY","occurredAt":1}""", DisplayName = "金额是字符串")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1.5,"currency":"CNY","occurredAt":1}""", DisplayName = "金额是小数")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1e2,"currency":"CNY","occurredAt":1}""", DisplayName = "金额是科学计数法")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":0,"currency":"CNY","occurredAt":1}""", DisplayName = "金额为零")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":-1,"currency":"CNY","occurredAt":1}""", DisplayName = "金额为负")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1000000000001,"currency":"CNY","occurredAt":1}""", DisplayName = "金额超上限")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":-9223372036854775808,"currency":"CNY","occurredAt":1}""", DisplayName = "金额是 long 的最小值")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":99999999999999999999,"currency":"CNY","occurredAt":1}""", DisplayName = "金额超出 long")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":null,"currency":"CNY","occurredAt":1}""", DisplayName = "金额为 null")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","currency":"CNY","occurredAt":1}""", DisplayName = "缺金额")]
    [DataRow("""{"eventId":"e","type":"refunded","orderRef":"o","refundRef":"r","amountMinor":0,"currency":"CNY","occurredAt":1}""", DisplayName = "退款金额为零")]
    [DataRow("""{"eventId":"e","type":"refunded","orderRef":"o","refundRef":"r","amountMinor":1000000000001,"currency":"CNY","occurredAt":1}""", DisplayName = "退款金额超上限")]
    [DataRow("""{"eventId":"e","type":"refunded","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "退款缺 refundRef")]
    [DataRow("""{"eventId":"e","type":"refunded","orderRef":"o","refundRef":"","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "refundRef 为空串")]
    [DataRow("""{"eventId":"e","type":"refunded","orderRef":"o","refundRef":"a b","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "refundRef 含空格")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","refundRef":"r","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "销售带了 refundRef")]
    [DataRow("""{"eventId":"e","type":"Paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "type 大小写不对")]
    [DataRow("""{"eventId":"e","type":"other","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "type 不认识")]
    [DataRow("""{"eventId":"e","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "缺 type")]
    [DataRow("""{"eventId":"e","type":"paid","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "缺 orderRef")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"a@b.c","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "orderRef 像邮箱")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o\n","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "orderRef 末尾带换行")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"订单","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "orderRef 含非 ASCII")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"a:b","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "orderRef 含冒号")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"\ud800","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "落单的代理项")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":7,"amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "orderRef 是数字")]
    [DataRow("""{"type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "缺 eventId")]
    [DataRow("""{"eventId":"","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "eventId 为空串")]
    [DataRow("""{"eventId":"a@b.c","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "eventId 像邮箱")]
    [DataRow("""{"eventId":"a\nb","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}""", DisplayName = "eventId 含换行")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"cny","occurredAt":1}""", DisplayName = "币种小写")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNYY","occurredAt":1}""", DisplayName = "币种四位")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"occurredAt":1}""", DisplayName = "缺币种")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY"}""", DisplayName = "缺 occurredAt")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":0}""", DisplayName = "occurredAt 为零")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":253402300800}""", DisplayName = "occurredAt 超出 DateTime")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":9223372036854775807}""", DisplayName = "occurredAt 是 long 的最大值")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":"2026-01-01"}""", DisplayName = "occurredAt 是字符串")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1,"sku":""}""", DisplayName = "sku 为空串")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1,"sku":"a b"}""", DisplayName = "sku 含空格")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1,}""", DisplayName = "多余的逗号")]
    [DataRow("""{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1} {}""", DisplayName = "后面还有内容")]
    [DataRow("""[{"eventId":"e","type":"paid","orderRef":"o","amountMinor":1,"currency":"CNY","occurredAt":1}]""", DisplayName = "数组")]
    [DataRow("null", DisplayName = "null")]
    [DataRow("{}", DisplayName = "空对象")]
    [DataRow("", DisplayName = "空体")]
    [DataRow("[[[[[[[[[[", DisplayName = "深层嵌套")]
    [DataRow("type=paid", DisplayName = "不是 JSON")]
    public async Task BadBody_IsRefusedWith400_AndNothingIsWritten(string body)
    {
        using SalesReportRig rig = new();

        SalesReportResult result = await rig.SendAsync(TestReporter.Utf8(body), Ct);

        AssertRefused(400, SalesReportCode.BadRequest, retryable: false, result);
        Assert.AreEqual(0, rig.Ledger.OrderCount);
    }

    [TestMethod]
    public async Task BodyWithInvalidUtf8_IsRefusedWith400()
    {
        using SalesReportRig rig = new();
        byte[] body = TestReporter.Paid();
        body[Array.IndexOf(body, (byte)'o')] = 0xFF;

        AssertRefused(400, SalesReportCode.BadRequest, retryable: false, await rig.SendAsync(body, Ct));
    }

    /// <summary>每个编号字段恰好 64 个字符可以,65 个不行;金额与时间的上下端点也可以。</summary>
    [TestMethod]
    public async Task BodyAtTheLimits_IsAccepted_OneStepOverIsNot()
    {
        using SalesReportRig rig = new();
        string longest = "Aa0._-" + new string('x', 58);

        AssertAccepted(SalesReportCode.Recorded, await rig.SendAsync(Body(longest, longest, longest, 1_000_000_000_000, 253_402_300_799), Ct));
        AssertAccepted(SalesReportCode.Recorded, await rig.SendAsync(Body("a:b/c", "min", "x", 1, 1), Ct));
        Assert.AreEqual(2, rig.Ledger.OrderCount);

        foreach (byte[] tooLong in (byte[][])
                 [
                     Body(longest + "x", "o", "s", 1, 1),
                     Body("e", longest + "x", "s", 1, 1),
                     Body("e", "o", longest + "x", 1, 1)
                 ])
        {
            AssertRefused(400, SalesReportCode.BadRequest, retryable: false, await rig.SendAsync(tooLong, Ct));
        }

        static byte[] Body(string eventId, string orderRef, string sku, long amountMinor, long occurredAt) =>
            JsonSerializer.SerializeToUtf8Bytes(new { eventId, type = "paid", orderRef, amountMinor, currency = "JPY", occurredAt, sku });
    }

    /// <summary>应答里的原因不许照抄请求体:它可能正好就是不该带上来的个人信息。</summary>
    [TestMethod]
    public async Task BadBody_ErrorDoesNotEchoTheBody()
    {
        using SalesReportRig rig = new();

        SalesReportResult result = await rig.SendAsync(TestReporter.Utf8("""{"eventId":"e","secret-name":"secret-value"}"""), Ct);

        Assert.IsFalse(result.Error!.Contains("secret", StringComparison.Ordinal), result.Error);
    }

    // ---- 401 ----

    [TestMethod]
    public async Task MissingCredentials_AreRefusedWith401()
    {
        using SalesReportRig rig = new();

        AssertRefused(401, SalesReportCode.SignatureInvalid, retryable: true, await rig.SendAsync(TestReporter.Paid(), null, Ct));
    }

    [TestMethod]
    public async Task UnknownKey_IsRefusedWith401()
    {
        using SalesReportRig rig = new();
        using TestReporter stranger = new();
        byte[] body = TestReporter.Paid();

        AssertRefused(401, SalesReportCode.KeyUnknown, retryable: true, await rig.SendAsync(body, stranger.Credentials(body, rig.Now), Ct));
        Assert.AreEqual(0, rig.Ledger.OrderCount);
    }

    /// <summary>别的插件的钥:签名本身完全正确(连路径里的插件 id 都签对了),也不许替这个插件记账。</summary>
    [TestMethod]
    public async Task KeyOfAnotherPlugin_IsRefusedWith401()
    {
        using SalesReportRig rig = new();
        using TestReporter neighbour = new();
        rig.Ledger.Register(neighbour, "example.other-plugin");
        byte[] body = TestReporter.Paid();

        AssertRefused(401, SalesReportCode.KeyUnknown, retryable: true, await rig.SendAsync(body, neighbour.Credentials(body, rig.Now), Ct));
        Assert.AreEqual(0, rig.Ledger.OrderCount);

        // 反过来也确认一遍:它替自己的插件记账是可以的,上面被拒不是因为签名本身有问题。
        AssertAccepted(SalesReportCode.Recorded, await rig.SendAsync(
            body, neighbour.Credentials(body, rig.Now, "example.other-plugin"), Ct, "example.other-plugin"));
    }

    [TestMethod]
    [DataRow(SalesReporterStatus.Revoked)]
    [DataRow("something-new")]
    public async Task KeyThatIsNotActive_IsRefusedWith401(string status)
    {
        using SalesReportRig rig = new();
        rig.Ledger.Reporters[rig.Reporter.Key.KeyId].Status = status;

        AssertRefused(401, SalesReportCode.KeyRevoked, retryable: true, await rig.SendAsync(TestReporter.Paid(), Ct));
        Assert.AreEqual(0, rig.Ledger.OrderCount);
    }

    [TestMethod]
    [DataRow(-301, false)]
    [DataRow(-300, true)]
    [DataRow(300, true)]
    [DataRow(301, false)]
    public async Task Timestamp_MustBeInsideTheWindow(int skewSeconds, bool accepted)
    {
        using SalesReportRig rig = new();
        byte[] body = TestReporter.Paid();

        SalesReportResult result = await rig.SendAsync(body, rig.Reporter.Credentials(body, rig.Now.AddSeconds(skewSeconds)), Ct);

        if (accepted)
        {
            AssertAccepted(SalesReportCode.Recorded, result);
        }
        else
        {
            AssertRefused(401, SalesReportCode.TimestampOutOfWindow, retryable: true, result);
            Assert.AreEqual(0, rig.Ledger.OrderCount);
        }
    }

    [TestMethod]
    public async Task SignatureOfAnotherBody_IsRefusedWith401()
    {
        using SalesReportRig rig = new();

        SalesReportResult result = await rig.SendAsync(
            TestReporter.Paid(amountMinor: 1), rig.Reporter.Credentials(TestReporter.Paid(amountMinor: 2), rig.Now), Ct);

        AssertRefused(401, SalesReportCode.SignatureInvalid, retryable: true, result);
        Assert.AreEqual(0, rig.Ledger.OrderCount);
    }

    [TestMethod]
    public async Task DamagedPublicKeyInStorage_IsRefusedWith401()
    {
        using SalesReportRig rig = new();
        rig.Ledger.Reporters[rig.Reporter.Key.KeyId].PublicKeySpki = "not-a-key";

        AssertRefused(401, SalesReportCode.SignatureInvalid, retryable: true, await rig.SendAsync(TestReporter.Paid(), Ct));
    }

    /// <summary>
    /// 先认人再看内容。反过来的话,内容不对会先回 400,而 400 是「放弃」——
    /// 何况没认出是谁之前,不该替他解析任何东西。
    /// </summary>
    [TestMethod]
    public async Task SignatureIsCheckedBeforeTheBody()
    {
        using SalesReportRig rig = new();

        SalesReportResult result = await rig.SendAsync(
            TestReporter.Utf8("garbage"), rig.Reporter.Credentials(TestReporter.Paid(), rig.Now), Ct);

        AssertRefused(401, SalesReportCode.SignatureInvalid, retryable: true, result);
    }

    // ---- 404 ----

    [TestMethod]
    public async Task MissingPlugin_IsRefusedWith404()
    {
        using SalesReportRig rig = new();
        rig.Ledger.Plugins.Clear();

        AssertRefused(404, SalesReportCode.PluginNotFound, retryable: true, await rig.SendAsync(TestReporter.Paid(), Ct));
        // 内容不对时也先回 404:404 是重试、400 是放弃,不能因为市场这边的问题让对方把上报扔了。
        AssertRefused(404, SalesReportCode.PluginNotFound, retryable: true, await rig.SendAsync(TestReporter.Utf8("{}"), Ct));
        Assert.AreEqual(0, rig.Ledger.OrderCount);
    }

    // ---- 409 ----

    [TestMethod]
    [DataRow(19_901, "CNY")]
    [DataRow(19_899, "CNY")]
    [DataRow(19_900, "USD")]
    public async Task Sale_AgainWithAnotherAmountOrCurrency_IsRefusedWith409(int amountMinor, string currency)
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(amountMinor: 19_900, currency: "CNY"), Ct);

        AssertRefused(409, SalesReportCode.AmountConflict, retryable: false,
            await rig.SendAsync(TestReporter.Paid(amountMinor: amountMinor, currency: currency), Ct));
        Assert.AreEqual(19_900, rig.Ledger.Order().GrossMinor);
        Assert.AreEqual("CNY", rig.Ledger.Order().Currency);
    }

    [TestMethod]
    public async Task Refund_AgainWithAnotherAmount_IsRefusedWith409()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(), Ct);
        await rig.SendAsync(TestReporter.Refunded("refund-1", 1_000), Ct);

        AssertRefused(409, SalesReportCode.AmountConflict, retryable: false,
            await rig.SendAsync(TestReporter.Refunded("refund-1", 1_001), Ct));
        Assert.AreEqual(1_000, rig.Ledger.Order().RefundedMinor);
    }

    [TestMethod]
    public async Task VoidedOrder_RefusesEverythingWith409()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(), Ct);
        await rig.SendAsync(TestReporter.Refunded("refund-1", 1_000), Ct);
        rig.Ledger.Change(o => o.VoidedAt = rig.Now.UtcDateTime);

        foreach (byte[] body in (byte[][])
                 [
                     TestReporter.Paid(),
                     TestReporter.Paid(amountMinor: 1),
                     TestReporter.Refunded("refund-1", 1_000),
                     TestReporter.Refunded("refund-2", 1)
                 ])
        {
            AssertRefused(409, SalesReportCode.OrderVoided, retryable: false, await rig.SendAsync(body, Ct));
        }
        Assert.HasCount(2, rig.Ledger.Order().Lines);
    }

    // ---- 422 ----

    [TestMethod]
    public async Task Refund_BeyondTheSale_IsRefusedWith422()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);

        AssertRefused(422, SalesReportCode.RefundExceedsSale, retryable: false,
            await rig.SendAsync(TestReporter.Refunded("refund-1", 1_001), Ct));

        await rig.SendAsync(TestReporter.Refunded("refund-2", 600), Ct);
        AssertRefused(422, SalesReportCode.RefundExceedsSale, retryable: false,
            await rig.SendAsync(TestReporter.Refunded("refund-3", 401), Ct));
        Assert.AreEqual(600, rig.Ledger.Order().RefundedMinor);
    }

    [TestMethod]
    public async Task Refund_InAnotherCurrency_IsRefusedWith422()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(currency: "CNY"), Ct);
        await rig.SendAsync(TestReporter.Refunded("refund-1", 1_000, currency: "CNY"), Ct);

        // 新的退款编号,以及已经入过账的退款编号换了币种,都一样。
        foreach (string refundRef in (string[])["refund-1", "refund-2"])
        {
            AssertRefused(422, SalesReportCode.CurrencyMismatch, retryable: false,
                await rig.SendAsync(TestReporter.Refunded(refundRef, 1_000, currency: "USD"), Ct));
        }
        Assert.AreEqual(1_000, rig.Ledger.Order().RefundedMinor);
    }

    // ---- 424 ----

    [TestMethod]
    public async Task Refund_BeforeTheSale_IsRefusedWith424_AndWorksOnceTheSaleArrives()
    {
        using SalesReportRig rig = new();

        AssertRefused(424, SalesReportCode.SaleNotFound, retryable: true, await rig.SendAsync(TestReporter.Refunded(), Ct));
        Assert.AreEqual(0, rig.Ledger.OrderCount, "乱序的退款不记账、也不暂存");

        AssertAccepted(SalesReportCode.Recorded, await rig.SendAsync(TestReporter.Paid(), Ct));
        AssertAccepted(SalesReportCode.Recorded, await rig.SendAsync(TestReporter.Refunded(), Ct));
    }

    // ---- 503 与并发 ----

    [TestMethod]
    public async Task Refund_BeatenByAnother_IsDecidedAgain()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);
        rig.Ledger.BeforeRefundWrite = Once(rig, () => Squeeze(rig, "refund-x", 600));

        // 读到的是「还能退 1000」,写的时候只剩 400 了。
        AssertRefused(422, SalesReportCode.RefundExceedsSale, retryable: false,
            await rig.SendAsync(TestReporter.Refunded("refund-1", 500), Ct));
        Assert.AreEqual(600, rig.Ledger.Order().RefundedMinor);

        rig.Ledger.BeforeRefundWrite = Once(rig, () => Squeeze(rig, "refund-y", 100));
        AssertAccepted(SalesReportCode.Recorded, await rig.SendAsync(TestReporter.Refunded("refund-1", 300), Ct));
        Assert.AreEqual(1_000, rig.Ledger.Order().RefundedMinor);
    }

    [TestMethod]
    public async Task Refund_BeatenByItself_IsDuplicate()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(amountMinor: 1_000), Ct);
        rig.Ledger.BeforeRefundWrite = Once(rig, () => Squeeze(rig, "refund-1", 500));

        AssertAccepted(SalesReportCode.Duplicate, await rig.SendAsync(TestReporter.Refunded("refund-1", 500), Ct));
        Assert.AreEqual(500, rig.Ledger.Order().RefundedMinor);
    }

    [TestMethod]
    public async Task Refund_OrderVoidedMeanwhile_IsRefusedWith409()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(), Ct);
        rig.Ledger.BeforeRefundWrite = Once(rig, () => rig.Ledger.Change(o => o.VoidedAt = rig.Now.UtcDateTime));

        AssertRefused(409, SalesReportCode.OrderVoided, retryable: false, await rig.SendAsync(TestReporter.Refunded(), Ct));
        Assert.HasCount(1, rig.Ledger.Order().Lines);
    }

    [TestMethod]
    public async Task Refund_AlwaysBeaten_GivesUpWith503AfterThreeRounds()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(), Ct);
        int n = 0;
        rig.Ledger.BeforeRefundWrite = () => Squeeze(rig, $"refund-x{n++}", 1);

        AssertRefused(503, SalesReportCode.LedgerBusy, retryable: true, await rig.SendAsync(TestReporter.Refunded("refund-1", 1), Ct));
        Assert.AreEqual(3, rig.Ledger.RefundAttempts);
        Assert.IsFalse(rig.Ledger.Order().Lines.Exists(l => l.Key == "refund:refund-1"));
    }

    [TestMethod]
    public async Task Sale_CollidesButCannotBeReadBack_IsRefusedWith503()
    {
        using SalesReportRig rig = new();
        rig.Ledger.InsertCollidesWithNothing = true;

        AssertRefused(503, SalesReportCode.LedgerBusy, retryable: true, await rig.SendAsync(TestReporter.Paid(), Ct));
    }

    /// <summary>
    /// 账本不可用,或写进去了却没能确认落稳:一律 503 让对方重试。既不能当成功(会丢账),也不能是放弃类。
    /// </summary>
    [TestMethod]
    [DataRow(nameof(FakeSalesLedger.RecordSaleAsync), false)]
    [DataRow(nameof(FakeSalesLedger.RecordRefundAsync), true)]
    [DataRow(nameof(FakeSalesLedger.FindOrderAsync), true)]
    public async Task LedgerUnavailable_IsRefusedWith503_AndTheRetryIsNotBookedTwice(string step, bool refund)
    {
        using SalesReportRig rig = new();
        if (refund)
        {
            await rig.SendAsync(TestReporter.Paid(), Ct);
        }
        byte[] body = refund ? TestReporter.Refunded() : TestReporter.Paid();
        rig.Ledger.Unavailable.Add(step);
        AssertRefused(503, SalesReportCode.LedgerBusy, retryable: true, await rig.SendAsync(body, Ct));

        rig.Ledger.Unavailable.Clear();
        SalesReportResult retried = await rig.SendAsync(body, Ct);

        AssertAccepted(step == nameof(FakeSalesLedger.FindOrderAsync) ? SalesReportCode.Recorded : SalesReportCode.Duplicate, retried);
        Assert.HasCount(refund ? 2 : 1, rig.Ledger.Order().Lines);
    }

    /// <summary>「重复」也是一句「你可以不再发了」,同样要先确认当初那次写入落稳了才能说。</summary>
    [TestMethod]
    public async Task Duplicate_ThatCannotBeConfirmed_IsRefusedWith503()
    {
        using SalesReportRig rig = new();
        await rig.SendAsync(TestReporter.Paid(), Ct);
        await rig.SendAsync(TestReporter.Refunded(), Ct);
        rig.Ledger.Unavailable.Add(nameof(FakeSalesLedger.ConfirmAsync));

        AssertRefused(503, SalesReportCode.LedgerBusy, retryable: true, await rig.SendAsync(TestReporter.Paid(), Ct));
        AssertRefused(503, SalesReportCode.LedgerBusy, retryable: true, await rig.SendAsync(TestReporter.Refunded(), Ct));

        rig.Ledger.Unavailable.Clear();
        AssertAccepted(SalesReportCode.Duplicate, await rig.SendAsync(TestReporter.Paid(), Ct));
        AssertAccepted(SalesReportCode.Duplicate, await rig.SendAsync(TestReporter.Refunded(), Ct));
    }

    // ---- 契约的表 ----

    /// <summary>上报方只看状态码:400 / 409 / 413 / 422 放弃,其余重试。这张表写死在这里,改了就是改契约。</summary>
    [TestMethod]
    [DataRow(SalesReportCode.BadRequest, 400, false)]
    [DataRow(SalesReportCode.KeyUnknown, 401, true)]
    [DataRow(SalesReportCode.KeyRevoked, 401, true)]
    [DataRow(SalesReportCode.SignatureInvalid, 401, true)]
    [DataRow(SalesReportCode.TimestampOutOfWindow, 401, true)]
    [DataRow(SalesReportCode.PluginNotFound, 404, true)]
    [DataRow(SalesReportCode.BodyIncomplete, 408, true)]
    [DataRow(SalesReportCode.AmountConflict, 409, false)]
    [DataRow(SalesReportCode.OrderVoided, 409, false)]
    [DataRow(SalesReportCode.BodyTooLarge, 413, false)]
    [DataRow(SalesReportCode.RefundExceedsSale, 422, false)]
    [DataRow(SalesReportCode.CurrencyMismatch, 422, false)]
    [DataRow(SalesReportCode.SaleNotFound, 424, true)]
    [DataRow(SalesReportCode.RateLimited, 429, true)]
    [DataRow(SalesReportCode.LedgerBusy, 503, true)]
    public void EveryFailureCode_HasItsStatusAndRetryRule(string code, int statusCode, bool retryable) =>
        AssertRefused(statusCode, code, retryable, SalesReportResult.Fail(code, "原因"));

    // ---- 日志 ----

    [TestMethod]
    public async Task Logs_NeverContainTheSignatureOrTheBody()
    {
        CapturingLogger logger = new();
        using SalesReportRig rig = new() { Logger = logger };
        List<string> secrets = [];

        byte[] good = TestReporter.Paid(amountMinor: 987_654_321);
        byte[] personal = TestReporter.Utf8("""{"eventId":"e","type":"paid","email":"someone@example.com"}""");
        foreach (byte[] body in (byte[][])[good, good, personal, TestReporter.Refunded("refund-1", 987_654_322)])
        {
            (string keyId, string timestamp, string signature) = rig.Reporter.Sign(body, rig.Now);
            secrets.Add(signature);
            Assert.IsTrue(ReportCredentials.TryParse(keyId, timestamp, signature, out ReportCredentials? credentials));
            await rig.SendAsync(body, credentials, Ct);
        }
        ReportCredentials stale = rig.Reporter.Credentials(good, rig.Now.AddDays(-1));
        await rig.SendAsync(good, stale, Ct);
        await rig.SendAsync(good, null, Ct, "injected\nline");

        string log = logger.Text;
        Assert.Contains("recorded", log, "一条日志都没抓到的话,下面全是空话");
        Assert.Contains("order-1", log);
        foreach (string secret in (string[])[.. secrets, "987654321", "987654322", "someone", "example.com", "amountMinor", "pro-yearly", "injected"])
        {
            Assert.IsFalse(log.Contains(secret, StringComparison.Ordinal), $"日志里出现了 {secret}:\n{log}");
        }
    }

    private sealed class CapturingLogger : ILogger<SalesReportService>
    {
        private readonly StringBuilder _text = new();

        public string Text => _text.ToString();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _text.AppendLine(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                _text.AppendLine(string.Join(' ', values.Select(v => v.Value)));
            }
            _text.AppendLine(exception?.ToString());
        }
    }

    // ---- 工具 ----

    private static void AssertAccepted(string code, SalesReportResult result)
    {
        Assert.AreEqual(code, result.Code, result.Error);
        Assert.AreEqual(200, result.StatusCode);
        Assert.IsNotNull(result.Receipt);
        Assert.IsNull(result.Error);
    }

    private static void AssertRefused(int statusCode, string code, bool retryable, SalesReportResult result)
    {
        Assert.AreEqual(code, result.Code);
        Assert.AreEqual(statusCode, result.StatusCode);
        Assert.AreEqual(retryable, result.Retryable);
        Assert.IsNull(result.Receipt);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Error), "失败必须说明原因");
    }

    /// <summary>抢在别人前面塞进一笔退款。</summary>
    private static void Squeeze(SalesReportRig rig, string refundRef, long amountMinor) =>
        rig.Ledger.Change(order =>
        {
            order.RefundedMinor += amountMinor;
            order.Lines.Add(new()
            {
                Key = SalesLine.RefundKey(refundRef),
                Kind = SalesLineKind.Refund,
                AmountMinor = -amountMinor,
                PostedAt = rig.Now.UtcDateTime,
                OccurredAt = rig.Now.UtcDateTime,
                KeyId = "k",
                EventId = "e"
            });
        });

    private static Action Once(SalesReportRig rig, Action action) =>
        () =>
        {
            rig.Ledger.BeforeRefundWrite = null;
            action();
        };
}
