using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using SnVerify.Domain.Models;
using SnVerify.Domain.Product;
using SnVerify.Services.Adb;
using SnVerify.Services.Logging;
using SnVerify.Services.Storage;
using SnVerify.Services.Yme009;
using SnVerify.Tests.Domain;

namespace SnVerify.Tests.Services
{
    [TestFixture]
    public class Yme009DeviceAccessCoordinatorTests
    {
        [Test]
        public async Task Should_AcceptUniqueStationTransport_When_ComChangesBetweenExchanges()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("B", "COM5"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));

            var access = await harness.Coordinator.AccessAsync(CancellationToken.None);

            Assert.That(access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(access.FormalContextDelivered, Is.True);
            Assert.That(access.Connection.BuildDirectedArguments("version"), Is.EqualTo("-t 9 version"));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(harness.Ports.Live, Is.EqualTo(0));

            var close = await harness.Coordinator.TryCloseAsync(CancellationToken.None);
            harness.Coordinator.Release();

            Assert.That(close.Disposition, Is.EqualTo(Yme009CloseDisposition.Sent));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4", "COM5" }));
            Assert.That(harness.Ports.Live, Is.EqualTo(0));
            Assert.That(access.Connection.IsRevoked, Is.True);
            Assert.That(access.Connection.AllowsBusinessUse, Is.False);
            Assert.That(access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
        }

        [Test]
        public async Task Should_DeliverFormalContext_When_ExactlyOneDeviceStateHasTransport()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));

            var result = await harness.Round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(result.Access.Connection.Stage, Is.EqualTo(Yme009ConnectionStage.Formal));
            Assert.That(result.Access.Connection.TransportId, Is.EqualTo("9"));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(result.CleanedUp, Is.True);
            Assert.That(result.Access.Connection.IsRevoked, Is.True);
            Assert.That(harness.Coordinator.IsObserving, Is.False);
        }

        [Test]
        public async Task Should_NotSelectAmongDeviceStates_When_MoreThanOneIsCommunicable()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"), new Yme009AdbDevice("OTHER", "device", "8"));

            var result = await harness.Round.RunAsync("SN-MANY", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AssociationFailed));
            Assert.That(result.Access.FormalContextDelivered, Is.False);
            Assert.That(result.Access.Connection.TransportId, Is.Empty);
            Assert.That(result.Access.FailureDetail, Does.Contain("数量=2"));
            Assert.That(() => result.Access.Connection.BuildDirectedArguments("version"), Throws.InvalidOperationException);
            Assert.That(string.Join("\n", harness.Lines), Does.Contain("多设备拒绝，device数量=2"));
            Assert.That(result.CleanedUp, Is.True);
            Assert.That(result.Access.Connection.IsRevoked, Is.True);
        }

        [Test]
        public async Task Should_NotDeliverFormalContext_When_UniqueDeviceHasNoTransport()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM6"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", " "));

            var result = await harness.Round.RunAsync("SN-NO-TID", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AssociationFailed));
            Assert.That(result.Access.FormalContextDelivered, Is.False);
            Assert.That(result.Access.Connection.TransportId, Is.Empty);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AssociationFailed));
            Assert.That(string.Join("\n", harness.Lines), Does.Contain("Transport ID 无效"));
        }

        [Test]
        public async Task Should_AcceptTransport_When_DeviceAppearsAfterAnEmptyQuery()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Adb.Sequence.Enqueue(Query());
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));

            var result = await harness.Round.RunAsync("SN-LATER", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(result.Access.Connection.TransportId, Is.EqualTo("9"));
            Assert.That(harness.Adb.Calls, Is.EqualTo(2));
        }

        [Test]
        public async Task Should_SendDisable_When_CdcIdentityChangesButCurrentPortIsUnique()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("B", "COM9"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));

            var result = await harness.Round.RunAsync("SN-CDC-CHANGE", CancellationToken.None);
            var text = string.Join("\n", harness.Lines);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(text, Does.Not.Contain("Disable "));
            Assert.That(text, Does.Contain("资源清理开始"));
            Assert.That(text, Does.Contain("正式上下文已作废"));
        }

        [Test]
        public async Task Should_SkipDisable_When_CurrentCdcIsMissingOrNotUniqueOrPortIsInvalid()
        {
            var missing = CreateHarness();
            missing.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), Yme009CdcScan.Found(new Yme009CdcCandidate[0]));
            missing.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));
            var missingResult = await missing.Round.RunAsync("SN-CDC-0", CancellationToken.None);
            Assert.That(missingResult.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(missingResult.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(missingResult.CleanedUp, Is.True);

            var many = CreateLoggedHarness();
            many.Discovery.Enqueue(
                One("A", "COM3"),
                One("A", "COM3"),
                One("A", "COM3"),
                One("A", "COM4"),
                Yme009CdcScan.Found(new[] { new Yme009CdcCandidate("B", "COM8"), new Yme009CdcCandidate("C", "COM9") }));
            many.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));
            var manyResult = await many.Round.RunAsync("SN-CDC-2", CancellationToken.None);
            Assert.That(manyResult.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(many.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(manyResult.Access.Connection.IsRevoked, Is.True);

            var invalidPort = CreateLoggedHarness();
            invalidPort.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("B", "LPT1"));
            invalidPort.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));
            var invalidResult = await invalidPort.Round.RunAsync("SN-COM", CancellationToken.None);
            Assert.That(invalidResult.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(invalidPort.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(string.Join("\n", invalidPort.Ports.Written), Does.Not.Contain(Yme009AtCommands.DisableAdb));
        }

        [Test]
        public async Task Should_SkipDisable_When_CurrentPortCannotOpen()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("B", "COM9"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));

            var result = await harness.Round.RunAsync("SN-OPEN", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(string.Join("\n", harness.Ports.Written), Does.Not.Contain(Yme009AtCommands.DisableAdb));
            Assert.That(result.Access.Connection.IsRevoked, Is.True);
        }

        [Test]
        public async Task Should_NotSendEnable_When_RediscoveredIdentityDiffers()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("B", "COM4"));

            var result = await harness.Round.RunAsync("SN-ENABLE-ID", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AtNotSent));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.Empty);
            Assert.That(string.Join("\n", harness.Lines), Does.Contain("身份不匹配"));
        }

        [Test]
        public async Task Should_NotClose_When_AtResultIsUncertain()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"));
            harness.Ports.Responses.Enqueue("ERROR");

            var result = await harness.Round.RunAsync("SN-2", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AtUncertain));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(harness.Ports.Live, Is.EqualTo(0));
        }

        [Test]
        public async Task Should_NotOpenPort_When_EnableRediscoveryIsNotUnique()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(
                One("A", "COM3"),
                One("A", "COM3"),
                One("A", "COM3"),
                Yme009CdcScan.Found(new[]
                {
                    new Yme009CdcCandidate("A", "COM4"),
                    new Yme009CdcCandidate("B", "COM5")
                }));

            var result = await harness.Round.RunAsync("SN-3", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AtNotSent));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.Empty);
        }

        [Test]
        public async Task Should_TimeOutWithoutAt_When_NoUniqueDeviceAppears()
        {
            var harness = CreateHarness();

            var result = await harness.Round.RunAsync("SN-4", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.WaitTimedOut));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.Empty);
            Assert.That(harness.Adb.Calls, Is.EqualTo(0));
        }

        [Test]
        public async Task Should_CloseAfterReadyFailure_When_NoCommunicableDeviceAppears()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM6"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "offline", "9"));

            var result = await harness.Round.RunAsync("SN-5", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.ReadyFailed));
            Assert.That(result.Access.FormalContextDelivered, Is.False);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(string.Join("\n", harness.Ports.Written), Does.Not.Contain(Yme009AtCommands.DisableAdb));
        }

        [Test]
        public async Task Should_StillCloseWithCleanupToken_When_WorkTokenIsCancelledAfterAt()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM7"));
            var cts = new CancellationTokenSource();
            harness.Adb.OnQuery = _ => cts.Cancel();

            var result = await harness.Round.RunAsync("SN-6", cts.Token);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.StoppedAfterAt));
            Assert.That(result.Access.AtConfirmed, Is.True);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(string.Join("\n", harness.Ports.Written), Does.Not.Contain(Yme009AtCommands.DisableAdb));
            Assert.That(result.Access.Connection.IsRevoked, Is.True);
        }

        [Test]
        public async Task Should_KeepAccessResult_When_CloseResponseIsUncertain()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Ports.Responses.Enqueue(OkResponse);
            harness.Ports.Responses.Enqueue("NO");
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "offline", "1"));

            var result = await harness.Round.RunAsync("SN-7", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.ReadyFailed));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(result.CleanedUp, Is.True);
            Assert.That(harness.Ports.Live, Is.EqualTo(0));
        }

        [Test]
        public async Task Should_RecordReadyAndCloseTimeline_When_OnlyOfflineDeviceAppears()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM6"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "offline", "9"));

            var result = await harness.Round.RunAsync("SN-LOG", CancellationToken.None);
            var text = string.Join("\n", harness.Lines);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.ReadyFailed));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(text, Does.Contain("[YME009][Round="));
            Assert.That(text, Does.Contain("[SN=SN-LOG]"));
            Assert.That(text, Does.Contain("CDC门禁通过。发送前复核通过"));
            Assert.That(text, Does.Contain("与上次身份一致=是"));
            Assert.That(text, Does.Contain("Enable 串口打开成功，COM=COM4"));
            Assert.That(text, Does.Contain("Enable 收到符合规则的成功响应"));
            Assert.That(text, Does.Contain("ADB Ready结束，分类=C"));
            Assert.That(text, Does.Contain("未选定唯一 ADB Transport"));
            Assert.That(text, Does.Not.Contain("进入关闭策略"));
            Assert.That(text, Does.Not.Contain("关闭结果="));
            Assert.That(text, Does.Contain("资源清理开始"));
            Assert.That(text, Does.Contain("临时上下文已作废"));
            Assert.That(text, Does.Contain("结果=ADB 未就绪"));
        }

        [Test]
        public async Task Should_RecordUncertainClose_When_DisableResponseDoesNotMatch()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Ports.Responses.Enqueue(OkResponse);
            harness.Ports.Responses.Enqueue("NO\r\n");
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "offline", "1"));

            var result = await harness.Round.RunAsync("SN-UNCERTAIN", CancellationToken.None);
            var text = string.Join("\n", harness.Lines);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.ReadyFailed));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(text, Does.Not.Contain("Disable "));
            Assert.That(text, Does.Not.Contain("关闭结果="));
            Assert.That(text, Does.Contain("结果=ADB 未就绪"));
        }

        [Test]
        public async Task Should_RecordTimeout_When_EnableResponseIsEmpty()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"));
            harness.Ports.Responses.Enqueue(string.Empty);

            var result = await harness.Round.RunAsync("SN-TIMEOUT", CancellationToken.None);
            var text = string.Join("\n", harness.Lines);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AtUncertain));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(text, Does.Contain("AT命令已写入"));
            Assert.That(text, Does.Contain("命令已发送但响应超时"));
            Assert.That(text, Does.Not.Contain(Yme009AtCommands.DisableAdb));
        }

        [Test]
        public async Task Should_RecordPortNotOpened_When_EnableRediscoveryIsNotUnique()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.Enqueue(
                One("A", "COM3"),
                One("A", "COM3"),
                One("A", "COM3"),
                Yme009CdcScan.Found(new[]
                {
                    new Yme009CdcCandidate("A", "COM4"),
                    new Yme009CdcCandidate("B", "COM5")
                }));

            var result = await harness.Round.RunAsync("SN-PORT", CancellationToken.None);
            var text = string.Join("\n", harness.Lines);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AtNotSent));
            Assert.That(text, Does.Contain("当前不是唯一设备，数量=2"));
            Assert.That(text, Does.Contain("串口未打开，命令未发送"));
        }

        [Test]
        public async Task Should_RecordDiscoveryException_When_ScanThrows()
        {
            var harness = CreateLoggedHarness();
            harness.Discovery.ThrowNext = new InvalidOperationException("setup-broken");

            var result = await harness.Round.RunAsync("SN-EX", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.WaitTimedOut));
            Assert.That(string.Join("\n", harness.Lines), Does.Contain("CDC发现抛出异常：InvalidOperationException setup-broken"));
        }

        [Test]
        public async Task Should_SaveThenDisable_When_InspectionPasses()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var openedAtSave = 0;
            var round = CreateInspectionRound(harness, PassRaw("SN-1"), saved, record =>
            {
                openedAtSave = harness.Ports.Opened.Count;
                record.Id = 11;
            });

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(result.RecordSaved, Is.True);
            Assert.That(result.RecordId, Is.EqualTo(11));
            Assert.That(result.OperatorText, Does.Contain("综合=PASS").And.Contain("记录已保存 Id=11"));
            Assert.That(saved[0].DeviceSN, Is.EqualTo("SN-1"));
            Assert.That(saved[0].ActualVersion, Is.EqualTo("SW-1"));
            Assert.That(saved[0].CitValue, Is.EqualTo("1"));
            Assert.That(saved[0].ChipId, Is.Null);
            Assert.That(openedAtSave, Is.EqualTo(1));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(string.Join("\n", harness.Ports.Written), Does.Not.Contain(Yme009AtCommands.DisableAdb));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(result.CleanedUp, Is.True);
            Assert.That(result.Access.Connection.IsRevoked, Is.True);
        }

        [Test]
        public async Task Should_SaveBusinessFailAndStillDisable_When_ProductionTestIsZero()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var round = CreateInspectionRound(harness, new Yme009RawBuilder().DeviceSn(Yme009FieldRaw.Succeeded("SN-1")).ProductionTest(Yme009FieldRaw.Succeeded("0")).Build(), saved, record => record.Id = 12);

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].Result, Is.EqualTo("FAIL"));
            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.CitFail));
            Assert.That(result.OperatorText, Does.Contain("综合=FAIL").And.Contain("记录已保存"));
            Assert.That(result.OperatorText, Does.Not.Contain("读取异常"));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
        }

        [Test]
        public async Task Should_SaveReadException_When_RequiredFieldTimesOut()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var round = CreateInspectionRound(harness, new Yme009RawBuilder().DeviceSn(Yme009FieldRaw.TimedOut()).Build(), saved, record => record.Id = 13);

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].Result, Is.EqualTo("FAIL"));
            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.ReadFail));
            Assert.That(saved[0].DeviceSN, Is.Null);
            Assert.That(saved[0].SnReadStatus, Is.EqualTo("TimedOut"));
            Assert.That(result.OperatorText, Does.Contain("读取异常").And.Contain("记录已保存"));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
        }

        [Test]
        public async Task Should_KeepPass_When_InformationFieldFails()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var raw = new Yme009RawBuilder().DeviceSn(Yme009FieldRaw.Succeeded("SN-1")).Imei1(Yme009FieldRaw.CommandFailed()).Build();
            var round = CreateInspectionRound(harness, raw, saved, record => record.Id = 14);

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].Result, Is.EqualTo("PASS"));
            Assert.That(saved[0].FailReason, Is.Null);
            Assert.That(saved[0].Imei1, Is.Null);
            Assert.That(saved[0].Imei1ReadStatus, Is.EqualTo("CommandFailed"));
            Assert.That(result.OperatorText, Does.Contain("综合=PASS"));
        }

        [Test]
        public async Task Should_DisableWithoutChangingResult_When_SaveFails()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var lines = new List<string>();
            var logging = new Mock<ILoggingService>();
            logging.Setup(item => item.LogInfo(It.IsAny<string>())).Callback<string>(lines.Add);
            logging.Setup(item => item.LogError(It.IsAny<string>(), It.IsAny<Exception>())).Callback<string, Exception>((message, _) => lines.Add(message));
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>())).ThrowsAsync(new InvalidOperationException("db"));
            var round = new Yme009RoundCoordinator(harness.Coordinator, logging.Object, null, new StubPropertyReader { Raw = PassRaw("SN-1") }, storage.Object);

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(result.RecordSaved, Is.False);
            Assert.That(result.OperatorText, Does.Contain("综合=PASS").And.Contain("记录未保存"));
            Assert.That(result.OperatorText, Does.Not.Contain("记录已保存"));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(string.Join("\n", lines), Does.Contain("记录保存失败").And.Contain("PASS"));
            Assert.That(result.Access.Connection.IsRevoked, Is.True);
        }

        [Test]
        public async Task Should_NotReadOrSave_When_AccessDoesNotDeliverFormalContext()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"), new Yme009AdbDevice("OTHER", "device", "8"));
            var reader = new StubPropertyReader { Raw = PassRaw("SN-1") };
            var storage = new Mock<IStorageService>();
            var round = new Yme009RoundCoordinator(harness.Coordinator, Mock.Of<ILoggingService>(), null, reader, storage.Object);

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-MANY", CancellationToken.None);

            Assert.That(reader.Calls, Is.EqualTo(0));
            storage.Verify(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()), Times.Never);
            Assert.That(result.OperatorText, Does.Contain("未保存检测记录").And.Not.Contain("记录已保存"));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
        }

        [Test]
        public async Task Should_NotReadOrSaveOrDisable_When_AtWasNotConfirmed()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("B", "COM4"));
            var reader = new StubPropertyReader { Raw = PassRaw("SN-1") };
            var storage = new Mock<IStorageService>();
            var round = new Yme009RoundCoordinator(harness.Coordinator, Mock.Of<ILoggingService>(), null, reader, storage.Object);

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AtNotSent));
            Assert.That(reader.Calls, Is.EqualTo(0));
            storage.Verify(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()), Times.Never);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.Empty);
            Assert.That(result.CleanedUp, Is.True);
        }

        [Test]
        public async Task Should_NotRead_When_TargetVersionIsMissing()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var reader = new StubPropertyReader { Raw = PassRaw("SN-1") };
            var storage = new Mock<IStorageService>();
            var round = new Yme009RoundCoordinator(harness.Coordinator, Mock.Of<ILoggingService>(), null, reader, storage.Object);

            round.UseInspection(new Yme009InspectionRequest(3, " "));
            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(reader.Calls, Is.EqualTo(0));
            storage.Verify(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()), Times.Never);
            Assert.That(result.OperatorText, Does.Contain("目标软件版本不能为空").And.Not.Contain("PASS"));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
        }

        [Test]
        public async Task Should_KeepSavedResult_When_DisableIsSkippedOrFails()
        {
            var harness = CreateHarness();
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));
            var saved = new List<TestRecord>();
            var round = CreateInspectionRound(harness, PassRaw("SN-1"), saved, record => record.Id = 15);

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var skipped = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(skipped.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(skipped.RecordSaved, Is.True);
            Assert.That(skipped.OperatorText, Does.Contain("综合=PASS").And.Contain("记录已保存"));

            var failed = CreateHarness();
            PrepareUniqueDevice(failed);
            failed.Ports.Responses.Enqueue(OkResponse);
            failed.Ports.Responses.Enqueue("NO\r\n");
            var failedSaved = new List<TestRecord>();
            var failedRound = CreateInspectionRound(failed, PassRaw("SN-1"), failedSaved, record => record.Id = 16);
            failedRound.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var failedResult = await failedRound.RunAsync("SN-1", CancellationToken.None);

            Assert.That(failedResult.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(failedResult.RecordSaved, Is.True);
            Assert.That(failedResult.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(failedResult.OperatorText, Does.Contain("综合=PASS").And.Contain("记录已保存"));
        }

        [Test]
        public async Task Should_StillCleanUp_When_ReadThrowsOrWorkIsCancelled()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var storage = new Mock<IStorageService>();
            var reader = new StubPropertyReader { Error = new InvalidOperationException("read") };
            var round = new Yme009RoundCoordinator(harness.Coordinator, Mock.Of<ILoggingService>(), null, reader, storage.Object);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var failed = await round.RunAsync("SN-1", CancellationToken.None);

            storage.Verify(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()), Times.Never);
            Assert.That(failed.OperatorText, Does.Contain("检测未完成，记录未保存"));
            Assert.That(failed.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(failed.Access.Connection.IsRevoked, Is.True);
            Assert.That(reader.SawBusinessUse, Is.True);

            var cancelled = CreateHarness();
            cancelled.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM7"));
            var cts = new CancellationTokenSource();
            cancelled.Adb.OnQuery = _ => cts.Cancel();
            var cancelStorage = new Mock<IStorageService>();
            var cancelReader = new StubPropertyReader { Raw = PassRaw("SN-1") };
            var cancelRound = new Yme009RoundCoordinator(cancelled.Coordinator, Mock.Of<ILoggingService>(), null, cancelReader, cancelStorage.Object);
            cancelRound.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var cancelResult = await cancelRound.RunAsync("SN-6", cts.Token);

            Assert.That(cancelReader.Calls, Is.EqualTo(0));
            cancelStorage.Verify(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()), Times.Never);
            Assert.That(cancelResult.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(cancelResult.Access.Connection.IsRevoked, Is.True);
            Assert.That(cancelResult.CleanedUp, Is.True);
        }

        [Test]
        public async Task Should_SaveDuplicateFail_When_HistoricalPassExists()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            string queriedSn = null;
            var storage = new Mock<IStorageService>();
            storage.Setup(item => item.GetYme009BatchScopeBySessionIdAsync(3))
                .ReturnsAsync(new Yme009BatchScope("YME009", "ORD-1"));
            storage.Setup(item => item.IsStickerSnPassedInBatchAsync("YME009", "ORD-1", It.IsAny<string>()))
                .Callback<string, string, string>((_, __, sn) => queriedSn = sn)
                .ReturnsAsync(true);
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()))
                .Callback<TestRecord>(record =>
                {
                    saved.Add(record);
                    record.Id = 21;
                })
                .Returns(Task.CompletedTask);
            var raw = new Yme009RawBuilder()
                .DeviceSn(Yme009FieldRaw.Succeeded(" SN-1 "))
                .ProductionTest(Yme009FieldRaw.Succeeded("0"))
                .Build();
            var round = new Yme009RoundCoordinator(harness.Coordinator, Mock.Of<ILoggingService>(), null, new StubPropertyReader { Raw = raw }, storage.Object);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);
            var snapshot = Yme009WorkstationSnapshot.FromResult(result, "SN-1");

            Assert.That(queriedSn, Is.EqualTo("SN-1"));
            Assert.That(queriedSn, Is.Not.EqualTo(" SN-1 "));
            Assert.That(saved, Has.Count.EqualTo(1));
            Assert.That(saved[0].Result, Is.EqualTo("FAIL"));
            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.SnDuplicate));
            Assert.That(saved[0].StickerSN, Is.EqualTo("SN-1"));
            Assert.That(result.Decision.ProductionTest, Is.EqualTo(Yme009ItemJudgment.Fail));
            Assert.That(result.Decision.DeviceSn, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.Decision.AgingReboot, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.Decision.SoftwareVersion, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.RecordSaved, Is.True);
            Assert.That(snapshot.PrimaryReason, Is.EqualTo("设备SN已经检验"));
            Assert.That(snapshot.SaveStatusText, Is.EqualTo(Yme009WorkstationText.Saved));
            Assert.That(snapshot.SaveStatusText, Is.Not.EqualTo(Yme009WorkstationText.RecordNotSaved));
        }

        [Test]
        public async Task Should_QueryTrimmedScannedSn_When_DeviceSnTextDiffersOnlyByWhitespace()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            string queriedSn = null;
            var storage = new Mock<IStorageService>();
            storage.Setup(item => item.GetYme009BatchScopeBySessionIdAsync(3))
                .ReturnsAsync(new Yme009BatchScope("YME009", "ORD-1"));
            storage.Setup(item => item.IsStickerSnPassedInBatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string, string>((_, __, sn) => queriedSn = sn)
                .ReturnsAsync(false);
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()))
                .Callback<TestRecord>(record => record.Id = 22)
                .Returns(Task.CompletedTask);
            var raw = new Yme009RawBuilder().DeviceSn(Yme009FieldRaw.Succeeded(" SN-1 ")).Build();
            var round = new Yme009RoundCoordinator(harness.Coordinator, Mock.Of<ILoggingService>(), null, new StubPropertyReader { Raw = raw }, storage.Object);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("  SN-1", CancellationToken.None);

            Assert.That(queriedSn, Is.EqualTo("SN-1"));
            Assert.That(result.Decision.Result, Is.EqualTo("PASS"));
            Assert.That(result.Decision.FailReason, Is.Null);
        }

        [Test]
        public async Task Should_NotQueryHistory_When_ScannedSnDiffersFromDeviceSn()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()))
                .Callback<TestRecord>(record =>
                {
                    saved.Add(record);
                    record.Id = 23;
                })
                .Returns(Task.CompletedTask);
            var raw = new Yme009RawBuilder()
                .DeviceSn(Yme009FieldRaw.Succeeded("DEV-9"))
                .AgingReboot(Yme009FieldRaw.Succeeded("0"))
                .Build();
            var round = new Yme009RoundCoordinator(harness.Coordinator, Mock.Of<ILoggingService>(), null, new StubPropertyReader { Raw = raw }, storage.Object);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);

            storage.Verify(item => item.GetYme009BatchScopeBySessionIdAsync(It.IsAny<int>()), Times.Never);
            storage.Verify(item => item.IsStickerSnPassedInBatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            Assert.That(saved[0].Result, Is.EqualTo("FAIL"));
            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.SnMismatch));
            Assert.That(result.Decision.DeviceSn, Is.EqualTo(Yme009ItemJudgment.Fail));
            Assert.That(result.Decision.AgingReboot, Is.EqualTo(Yme009ItemJudgment.Fail));
            Assert.That(result.Decision.ProductionTest, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.Decision.FailReason, Is.Not.EqualTo(Yme009FailReasonCodes.SnDuplicate));
            Assert.That(result.Decision.FailReason, Is.Not.EqualTo(Yme009FailReasonCodes.PassHistoryQueryFail));
        }

        [Test]
        public async Task Should_NotQueryHistory_When_DeviceSnTimesOut()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var storage = new Mock<IStorageService>();
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()))
                .Callback<TestRecord>(record => record.Id = 24)
                .Returns(Task.CompletedTask);
            var round = new Yme009RoundCoordinator(
                harness.Coordinator,
                Mock.Of<ILoggingService>(),
                null,
                new StubPropertyReader { Raw = new Yme009RawBuilder().DeviceSn(Yme009FieldRaw.TimedOut()).Build() },
                storage.Object);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);

            storage.Verify(item => item.IsStickerSnPassedInBatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            Assert.That(result.Decision.Result, Is.EqualTo("FAIL"));
            Assert.That(result.Decision.FailReason, Is.EqualTo(Yme009FailReasonCodes.ReadFail));
            Assert.That(result.Decision.FailReason, Is.Not.EqualTo(Yme009FailReasonCodes.SnMismatch));
            Assert.That(result.Decision.SoftwareVersion, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.Decision.ProductionTest, Is.EqualTo(Yme009ItemJudgment.Pass));
        }

        [Test]
        public async Task Should_SaveQueryFailure_When_HistoryLookupThrows()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            storage.Setup(item => item.GetYme009BatchScopeBySessionIdAsync(It.IsAny<int>()))
                .ThrowsAsync(new InvalidOperationException("db"));
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()))
                .Callback<TestRecord>(record =>
                {
                    saved.Add(record);
                    record.Id = 25;
                })
                .Returns(Task.CompletedTask);
            var raw = new Yme009RawBuilder()
                .DeviceSn(Yme009FieldRaw.Succeeded("SN-1"))
                .ProductionTest(Yme009FieldRaw.Succeeded("0"))
                .Build();
            var round = new Yme009RoundCoordinator(harness.Coordinator, Mock.Of<ILoggingService>(), null, new StubPropertyReader { Raw = raw }, storage.Object);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);
            var snapshot = Yme009WorkstationSnapshot.FromResult(result, "SN-1");

            Assert.That(saved, Has.Count.EqualTo(1));
            Assert.That(saved[0].Result, Is.EqualTo("FAIL"));
            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.PassHistoryQueryFail));
            Assert.That(saved[0].FailReason, Is.Not.EqualTo(Yme009FailReasonCodes.SnDuplicate));
            Assert.That(result.Decision.Bucket, Is.EqualTo(Yme009StatisticBucket.ReadException));
            Assert.That(result.Decision.ProductionTest, Is.EqualTo(Yme009ItemJudgment.Fail));
            Assert.That(result.Decision.DeviceSn, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.RecordSaved, Is.True);
            Assert.That(snapshot.PrimaryReason, Is.EqualTo(Yme009FailReasonCodes.PassHistoryQueryFailText));
            Assert.That(snapshot.OverallText, Is.EqualTo("FAIL"));
        }

        [Test]
        public async Task Should_ShowRecordNotSaved_When_QueryFailureCannotBeSaved()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var storage = new Mock<IStorageService>();
            storage.Setup(item => item.GetYme009BatchScopeBySessionIdAsync(It.IsAny<int>()))
                .ReturnsAsync((Yme009BatchScope)null);
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()))
                .ThrowsAsync(new InvalidOperationException("db"));
            var round = new Yme009RoundCoordinator(harness.Coordinator, Mock.Of<ILoggingService>(), null, new StubPropertyReader { Raw = PassRaw("SN-1") }, storage.Object);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);
            var snapshot = Yme009WorkstationSnapshot.FromResult(result, "SN-1");

            Assert.That(result.RecordSaved, Is.False);
            Assert.That(result.Decision.Result, Is.EqualTo("FAIL"));
            Assert.That(result.Decision.FailReason, Is.EqualTo(Yme009FailReasonCodes.PassHistoryQueryFail));
            Assert.That(snapshot.SaveStatusText, Is.EqualTo("记录未保存"));
            Assert.That(snapshot.OverallText, Is.EqualTo("FAIL"));
            storage.Verify(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()), Times.Once);
        }

        [Test]
        public async Task Should_ShowNotEnabledAndStillQueryHistory_When_SessionHasNoExpectedDataSet()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            storage.Setup(item => item.SessionHasYme009ExpectedDataSetAsync(It.IsAny<int>())).ReturnsAsync(false);
            SetupSave(storage, saved, 31);
            var round = CreateExpectedRound(harness, PassRaw("SN-1"), storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].Result, Is.EqualTo("PASS"));
            Assert.That(saved[0].FailReason, Is.Null);
            Assert.That(result.Decision.ExpectedIdentity.JudgmentText, Is.EqualTo("未启用"));
            Assert.That(result.Decision.DeviceSn, Is.EqualTo(Yme009ItemJudgment.Pass));
            storage.Verify(item => item.IsStickerSnPassedInBatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            storage.Verify(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public async Task Should_ShowNotExecutedAndKeepSnMismatch_When_DeviceSnDiffers()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            EnableExpectedData(storage);
            SetupSave(storage, saved, 32);
            var raw = new Yme009RawBuilder().DeviceSn(Yme009FieldRaw.Succeeded("DEVICE")).Build();
            var round = CreateExpectedRound(harness, raw, storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);
            var snapshot = Yme009WorkstationSnapshot.FromResult(result, "SN-1");

            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.SnMismatch));
            Assert.That(result.Decision.DeviceSn, Is.EqualTo(Yme009ItemJudgment.Fail));
            Assert.That(result.Decision.SoftwareVersion, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.Decision.ProductionTest, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.Decision.AgingReboot, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.Decision.ExpectedIdentity.JudgmentText, Is.EqualTo("未执行"));
            Assert.That(snapshot.ExpectedIdentityJudgment, Is.EqualTo("未执行"));
            Assert.That(snapshot.ExpectedIdentityReason, Is.Empty);
            storage.Verify(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
            storage.Verify(item => item.IsStickerSnPassedInBatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public async Task Should_FailIdentityWithoutQuery_When_DeviceSnCannotBeReadAndExcelIsEnabled()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            EnableExpectedData(storage);
            SetupSave(storage, saved, 33);
            var round = CreateExpectedRound(harness, new Yme009RawBuilder().DeviceSn(Yme009FieldRaw.TimedOut()).Build(), storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.ReadFail));
            Assert.That(result.Decision.ExpectedIdentity.JudgmentText, Is.EqualTo("FAIL"));
            Assert.That(result.Decision.ExpectedIdentity.Detail, Is.EqualTo("无法取得有效值：SN"));
            Assert.That(result.Decision.ProductionTest, Is.EqualTo(Yme009ItemJudgment.Pass));
            storage.Verify(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public async Task Should_PassIdentity_When_ScannedSnMatchesExpectedDevice()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            EnableExpectedData(storage);
            storage.Setup(item => item.FindYme009ExpectedDeviceAsync(3, "SN-1")).ReturnsAsync(ExpectedDevice("SN-1"));
            SetupSave(storage, saved, 34);
            var round = CreateExpectedRound(harness, PassRaw("SN-1"), storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].Result, Is.EqualTo("PASS"));
            Assert.That(saved[0].FailReason, Is.Null);
            Assert.That(result.Decision.ExpectedIdentity.JudgmentText, Is.EqualTo("PASS"));
            Assert.That(result.Decision.Bucket, Is.EqualTo(Yme009StatisticBucket.Pass));
            storage.Verify(item => item.FindYme009ExpectedDeviceAsync(3, "SN-1"), Times.Once);
        }

        [Test]
        public async Task Should_FailOverallWithoutFailCode_When_ExcelDoesNotContainSn()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            EnableExpectedData(storage);
            storage.Setup(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()))
                .ReturnsAsync(Yme009ExpectedDeviceLookup.NotFound);
            SetupSave(storage, saved, 35);
            var round = CreateExpectedRound(harness, PassRaw("SN-1"), storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);
            var snapshot = Yme009WorkstationSnapshot.FromResult(result, "SN-1");

            Assert.That(saved, Has.Count.EqualTo(1));
            Assert.That(saved[0].Result, Is.EqualTo("FAIL"));
            Assert.That(saved[0].FailReason, Is.Null);
            Assert.That(Yme009FailReasonCodes.IsBusiness(saved[0].FailReason), Is.False);
            Assert.That(Yme009FailReasonCodes.IsReadException(saved[0].FailReason), Is.False);
            Assert.That(result.Decision.Bucket, Is.EqualTo(Yme009StatisticBucket.Unregistered));
            Assert.That(result.Decision.DeviceSn, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.Decision.ProductionTest, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(snapshot.ExpectedIdentityJudgment, Is.EqualTo("FAIL"));
            Assert.That(snapshot.ExpectedIdentityReason, Is.EqualTo("Excel 中不存在该设备"));
            Assert.That(snapshot.OverallText, Is.EqualTo("FAIL"));
            Assert.That(snapshot.PrimaryReason, Is.Empty);
        }

        [Test]
        public async Task Should_FailIdentityWithoutQuery_When_ImeiCannotBeReadAndExcelIsEnabled()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            EnableExpectedData(storage);
            SetupSave(storage, saved, 36);
            var raw = new Yme009RawBuilder()
                .DeviceSn(Yme009FieldRaw.Succeeded("SN-1"))
                .Imei1(Yme009FieldRaw.CommandFailed())
                .Build();
            var round = CreateExpectedRound(harness, raw, storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].Result, Is.EqualTo("FAIL"));
            Assert.That(saved[0].FailReason, Is.Null);
            Assert.That(result.Decision.ExpectedIdentity.Detail, Is.EqualTo("无法取得有效值：IMEI1"));
            Assert.That(result.Decision.ProductionTest, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.Decision.SoftwareVersion, Is.EqualTo(Yme009ItemJudgment.Pass));
            storage.Verify(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public async Task Should_LeaveHistoricalPassUnresolved_When_ExpectedDataIsEnabled()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            storage.Setup(item => item.GetYme009BatchScopeBySessionIdAsync(It.IsAny<int>()))
                .ReturnsAsync(new Yme009BatchScope("P-YME", "ORD-YME"));
            storage.Setup(item => item.IsStickerSnPassedInBatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);
            EnableExpectedData(storage);
            SetupSave(storage, saved, 37);
            var round = CreateExpectedRound(harness, PassRaw("SN-1"), storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);
            var snapshot = Yme009WorkstationSnapshot.FromResult(result, "SN-1");

            Assert.That(saved[0].Result, Is.EqualTo("FAIL"));
            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.SnDuplicate));
            Assert.That(result.Decision.ExpectedIdentity.Disposition, Is.EqualTo(Yme009ExpectedIdentityDisposition.HistoricalPassUnresolved));
            Assert.That(result.Decision.ExpectedIdentity.JudgmentText, Is.Empty);
            Assert.That(snapshot.ExpectedIdentityJudgment, Is.Empty);
            Assert.That(snapshot.ExpectedIdentityReason, Is.Empty);
            Assert.That(snapshot.PrimaryReason, Is.EqualTo("设备SN已经检验"));
            Assert.That(snapshot.ExpectedIdentityJudgment, Is.Not.EqualTo("PASS").And.Not.EqualTo("FAIL").And.Not.EqualTo("未启用").And.Not.EqualTo("未执行"));
            storage.Verify(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
            storage.Verify(item => item.IsStickerSnPassedInBatchAsync("P-YME", "ORD-YME", "SN-1"), Times.Once);
        }

        [Test]
        public async Task Should_KeepPassHistoryFailureAndStillCompare_When_HistoryQueryFails()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            storage.Setup(item => item.GetYme009BatchScopeBySessionIdAsync(It.IsAny<int>()))
                .ThrowsAsync(new InvalidOperationException("history"));
            EnableExpectedData(storage);
            storage.Setup(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()))
                .ReturnsAsync(ExpectedDevice("SN-1"));
            SetupSave(storage, saved, 38);
            var round = CreateExpectedRound(harness, PassRaw("SN-1"), storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.PassHistoryQueryFail));
            Assert.That(result.Decision.ExpectedIdentity.JudgmentText, Is.EqualTo("PASS"));
            Assert.That(result.Decision.Bucket, Is.EqualTo(Yme009StatisticBucket.ReadException));
            storage.Verify(item => item.FindYme009ExpectedDeviceAsync(3, "SN-1"), Times.Once);
        }

        [Test]
        public async Task Should_SaveUnresolved_When_ExpectedDeviceQueryThrows()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            EnableExpectedData(storage);
            storage.Setup(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()))
                .ThrowsAsync(new InvalidOperationException("expected"));
            SetupSave(storage, saved, 39);
            var round = CreateExpectedRound(harness, PassRaw("SN-1"), storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);
            var snapshot = Yme009WorkstationSnapshot.FromResult(result, "SN-1");

            Assert.That(saved, Has.Count.EqualTo(1));
            Assert.That(saved[0].Result, Is.EqualTo(Yme009ResultClassifier.UnresolvedResult));
            Assert.That(saved[0].FailReason, Is.Null);
            Assert.That(saved[0].IdentityDisposition, Is.EqualTo(Yme009ExpectedIdentityDisposition.QueryUnresolved.ToString()));
            Assert.That(saved[0].IdentityDetail, Is.EqualTo("InvalidOperationException：expected"));
            Assert.That(result.RecordSaved, Is.True);
            Assert.That(result.Decision.ExpectedIdentity.Disposition, Is.EqualTo(Yme009ExpectedIdentityDisposition.QueryUnresolved));
            Assert.That(result.Decision.ExpectedIdentity.JudgmentText, Is.Empty);
            Assert.That(result.Decision.DeviceSn, Is.EqualTo(Yme009ItemJudgment.Pass));
            Assert.That(result.OperatorText, Does.Not.Contain("检测未完成"));
            Assert.That(result.OperatorText, Does.Contain(Yme009ResultClassifier.UnresolvedResult));
            Assert.That(snapshot.OverallText, Is.EqualTo(Yme009ResultClassifier.UnresolvedResult));
            Assert.That(snapshot.HeadlineKind, Is.EqualTo(Yme009HeadlineKind.Unresolved));
        }

        [Test]
        public async Task Should_OmitSensitiveQueryText_When_ExpectedDeviceQueryThrows()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            EnableExpectedData(storage);
            storage.Setup(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()))
                .ThrowsAsync(new InvalidOperationException(@"Data Source=C:\secret\sn.db;Password=hidden"));
            SetupSave(storage, saved, 41);
            var round = CreateExpectedRound(harness, PassRaw("SN-1"), storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].Result, Is.EqualTo(Yme009ResultClassifier.UnresolvedResult));
            Assert.That(saved[0].IdentityDetail, Does.Contain("InvalidOperationException"));
            Assert.That(saved[0].IdentityDetail, Does.Contain(Yme009ExpectedIdentityCheck.QueryUnresolvedFallbackDetail));
            Assert.That(saved[0].IdentityDetail, Does.Not.Contain("Data Source"));
            Assert.That(saved[0].IdentityDetail, Does.Not.Contain("Password"));
            Assert.That(saved[0].IdentityDetail, Does.Not.Contain("secret"));
        }

        [Test]
        public async Task Should_KeepDuplicateFailure_When_ExpectedDataSetQueryThrows()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            storage.Setup(item => item.GetYme009BatchScopeBySessionIdAsync(It.IsAny<int>()))
                .ReturnsAsync(new Yme009BatchScope("P-YME", "ORD-YME"));
            storage.Setup(item => item.IsStickerSnPassedInBatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(true);
            storage.Setup(item => item.SessionHasYme009ExpectedDataSetAsync(It.IsAny<int>()))
                .ThrowsAsync(new InvalidOperationException("dataset"));
            SetupSave(storage, saved, 42);
            var round = CreateExpectedRound(harness, PassRaw("SN-1"), storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].Result, Is.EqualTo(Yme009ResultClassifier.FailResult));
            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.SnDuplicate));
            Assert.That(result.Decision.ExpectedIdentity.Disposition, Is.EqualTo(Yme009ExpectedIdentityDisposition.QueryUnresolved));
            Assert.That(saved[0].IdentityDetail, Is.EqualTo("InvalidOperationException：dataset"));
            storage.Verify(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public async Task Should_KeepFiveItemFailure_When_ExpectedDataSetQueryThrows()
        {
            var harness = CreateHarness();
            PrepareUniqueDevice(harness);
            var saved = new List<TestRecord>();
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            storage.Setup(item => item.SessionHasYme009ExpectedDataSetAsync(It.IsAny<int>()))
                .ThrowsAsync(new InvalidOperationException("dataset"));
            SetupSave(storage, saved, 40);
            var raw = new Yme009RawBuilder()
                .DeviceSn(Yme009FieldRaw.Succeeded("SN-1"))
                .ProductionTest(Yme009FieldRaw.Succeeded("0"))
                .Build();
            var round = CreateExpectedRound(harness, raw, storage);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));

            var result = await round.RunAsync("SN-1", CancellationToken.None);

            Assert.That(saved[0].Result, Is.EqualTo("FAIL"));
            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.CitFail));
            Assert.That(result.Decision.ExpectedIdentity.Disposition, Is.EqualTo(Yme009ExpectedIdentityDisposition.QueryUnresolved));
            Assert.That(result.Decision.ExpectedIdentity.JudgmentText, Is.Empty);
            Assert.That(result.Decision.ProductionTest, Is.EqualTo(Yme009ItemJudgment.Fail));
            storage.Verify(item => item.FindYme009ExpectedDeviceAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
        }

        private static void PrepareUniqueDevice(Harness harness)
        {
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));
        }

        private static void PreparePresent(Harness harness, string secondTransport)
        {
            harness.Interface.Presence = Yme009AdbInterfacePresence.ConfirmedPresent;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"));
            harness.Adb.Sequence.Enqueue(Query(new Yme009AdbDevice("SER", "device", "9")));
            harness.Adb.Next = secondTransport == null
                ? Query()
                : Query(new Yme009AdbDevice("SER", "device", secondTransport));
        }

        private static Yme009FieldCommandResult ClosedSample()
        {
            return new Yme009FieldCommandResult(
                ProcessExecutionResult.Failure("Process exited with code 1", "error: closed", 1),
                Yme009FieldRaw.CommandFailed());
        }

        private static Yme009FieldCommandResult SnSample(string serial)
        {
            return new Yme009FieldCommandResult(ProcessExecutionResult.Success(serial), Yme009FieldRaw.Succeeded(serial));
        }

        private static async Task<ProbeRun> RunPresentSample(Yme009FieldCommandResult sample)
        {
            return await RunInterfaceSample(Yme009AdbInterfacePresence.ConfirmedPresent, sample);
        }

        private static async Task<ProbeRun> RunInterfaceSample(Yme009AdbInterfacePresence presence, Yme009FieldCommandResult sample)
        {
            var harness = CreateHarness();
            if (presence == Yme009AdbInterfacePresence.ConfirmedPresent)
                PreparePresent(harness, "10");
            else
            {
                harness.Interface.Presence = presence;
                PrepareUniqueDevice(harness);
            }

            var reader = new ProbeReader();
            reader.Samples.Enqueue(sample);
            var saved = new List<TestRecord>();
            var round = CreateProbeRound(harness, reader, saved, 41);
            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-1", CancellationToken.None);
            return new ProbeRun { Harness = harness, Reader = reader, Saved = saved, Result = result };
        }

        private static Task<ProbeRun> RunClosedWithoutRecovery(Yme009AdbInterfacePresence presence)
        {
            return RunInterfaceSample(presence, ClosedSample());
        }

        private static Yme009RoundCoordinator CreateProbeRound(
            Harness harness,
            ProbeReader reader,
            List<TestRecord> saved,
            int id)
        {
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()))
                .Callback<TestRecord>(record =>
                {
                    saved.Add(record);
                    record.Id = id;
                })
                .Returns(Task.CompletedTask);
            return new Yme009RoundCoordinator(
                harness.Coordinator,
                Mock.Of<ILoggingService>(),
                null,
                reader,
                storage.Object);
        }

        private sealed class ProbeRun
        {
            public Harness Harness { get; set; }

            public ProbeReader Reader { get; set; }

            public List<TestRecord> Saved { get; set; }

            public Yme009RoundResult Result { get; set; }
        }

        private sealed class ProbeReader : IYme009PropertyReader
        {
            public Queue<Yme009FieldCommandResult> Samples { get; } = new Queue<Yme009FieldCommandResult>();

            public List<Yme009DeviceConnection> SnConnections { get; } = new List<Yme009DeviceConnection>();

            public List<string> SnTransports { get; } = new List<string>();

            public List<bool> SnUsable { get; } = new List<bool>();

            public List<string> ReadTransports { get; } = new List<string>();

            public Yme009FieldRaw SeenPrefetch { get; private set; }

            public Yme009DeviceConnection ReadConnection { get; private set; }

            public int ReadCalls { get; private set; }

            public int SnCalls
            {
                get { return SnConnections.Count; }
            }

            public Task<Yme009FieldCommandResult> ReadDeviceSnAsync(Yme009DeviceConnection connection, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SnConnections.Add(connection);
                SnTransports.Add(connection.TransportId);
                SnUsable.Add(connection.AllowsBusinessUse);
                return Task.FromResult(Samples.Dequeue());
            }

            public Task<Yme009RawAttributeSet> ReadAsync(Yme009DeviceConnection connection, CancellationToken cancellationToken)
            {
                return ReadAsync(connection, Yme009FieldRaw.Succeeded("SN-1"), cancellationToken);
            }

            public Task<Yme009RawAttributeSet> ReadAsync(
                Yme009DeviceConnection connection,
                Yme009FieldRaw prefetchedDeviceSn,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadCalls++;
                ReadConnection = connection;
                ReadTransports.Add(connection.TransportId);
                SeenPrefetch = prefetchedDeviceSn;
                return Task.FromResult(new Yme009RawAttributeSet(
                    prefetchedDeviceSn,
                    Yme009FieldRaw.Succeeded("SW-1"),
                    Yme009FieldRaw.Succeeded("IMEI1"),
                    Yme009FieldRaw.Succeeded("IMEI2"),
                    Yme009FieldRaw.Succeeded("AA:BB"),
                    Yme009FieldRaw.Succeeded("1"),
                    Yme009FieldRaw.Succeeded("1")));
            }
        }

        private static Yme009RawAttributeSet PassRaw(string serial)
        {
            return new Yme009RawBuilder().DeviceSn(Yme009FieldRaw.Succeeded(serial)).Build();
        }

        private static void SetupNoHistoricalPass(Mock<IStorageService> storage)
        {
            storage.Setup(item => item.GetYme009BatchScopeBySessionIdAsync(It.IsAny<int>()))
                .ReturnsAsync(new Yme009BatchScope("P-YME", "ORD-YME"));
            storage.Setup(item => item.IsStickerSnPassedInBatchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(false);
        }

        private static void EnableExpectedData(Mock<IStorageService> storage)
        {
            storage.Setup(item => item.SessionHasYme009ExpectedDataSetAsync(It.IsAny<int>())).ReturnsAsync(true);
        }

        private static void SetupSave(Mock<IStorageService> storage, List<TestRecord> saved, int id)
        {
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()))
                .Callback<TestRecord>(record =>
                {
                    saved.Add(record);
                    record.Id = id;
                })
                .Returns(Task.CompletedTask);
        }

        private static Yme009RoundCoordinator CreateExpectedRound(
            Harness harness,
            Yme009RawAttributeSet raw,
            Mock<IStorageService> storage)
        {
            return new Yme009RoundCoordinator(
                harness.Coordinator,
                Mock.Of<ILoggingService>(),
                null,
                new StubPropertyReader { Raw = raw },
                storage.Object);
        }

        private static Yme009ExpectedDeviceLookup ExpectedDevice(string sn)
        {
            return Yme009ExpectedDeviceLookup.Hit(new Yme009ExpectedDeviceRow(sn, "AA:BB", "IMEI1", "IMEI2"));
        }

        private static Yme009RoundCoordinator CreateInspectionRound(
            Harness harness,
            Yme009RawAttributeSet raw,
            List<TestRecord> saved,
            Action<TestRecord> accept)
        {
            var storage = new Mock<IStorageService>();
            SetupNoHistoricalPass(storage);
            storage.Setup(item => item.SaveTestRecordAsync(It.IsAny<TestRecord>()))
                .Callback<TestRecord>(record =>
                {
                    saved.Add(record);
                    accept(record);
                })
                .Returns(Task.CompletedTask);
            return new Yme009RoundCoordinator(
                harness.Coordinator,
                Mock.Of<ILoggingService>(),
                null,
                new StubPropertyReader { Raw = raw },
                storage.Object);
        }

        private sealed class StubPropertyReader : IYme009PropertyReader
        {
            public Yme009RawAttributeSet Raw { get; set; }

            public Exception Error { get; set; }

            public int Calls { get; private set; }

            public int SnCalls { get; private set; }

            public bool SawBusinessUse { get; private set; }

            public Task<Yme009RawAttributeSet> ReadAsync(Yme009DeviceConnection connection, CancellationToken cancellationToken)
            {
                return CompleteRead(connection, null, cancellationToken);
            }

            public Task<Yme009RawAttributeSet> ReadAsync(
                Yme009DeviceConnection connection,
                Yme009FieldRaw prefetchedDeviceSn,
                CancellationToken cancellationToken)
            {
                return CompleteRead(connection, prefetchedDeviceSn, cancellationToken);
            }

            public Task<Yme009FieldCommandResult> ReadDeviceSnAsync(Yme009DeviceConnection connection, CancellationToken cancellationToken)
            {
                SawBusinessUse = connection != null && connection.AllowsBusinessUse;
                cancellationToken.ThrowIfCancellationRequested();
                if (Error != null)
                    throw Error;

                SnCalls++;
                var field = Raw == null ? Yme009FieldRaw.CommandFailed() : Raw.DeviceSn;
                return Task.FromResult(new Yme009FieldCommandResult(ExecutionFor(field), field));
            }

            private Task<Yme009RawAttributeSet> CompleteRead(
                Yme009DeviceConnection connection,
                Yme009FieldRaw prefetchedDeviceSn,
                CancellationToken cancellationToken)
            {
                Calls++;
                SawBusinessUse = connection != null && connection.AllowsBusinessUse;
                cancellationToken.ThrowIfCancellationRequested();
                if (Error != null)
                    throw Error;
                if (prefetchedDeviceSn == null || Raw == null)
                    return Task.FromResult(Raw);

                return Task.FromResult(new Yme009RawAttributeSet(
                    prefetchedDeviceSn,
                    Raw.SoftwareVersion,
                    Raw.Imei1,
                    Raw.Imei2,
                    Raw.WifiMac,
                    Raw.ProductionTest,
                    Raw.AgingReboot));
            }

            private static ProcessExecutionResult ExecutionFor(Yme009FieldRaw field)
            {
                if (field != null && field.CommandSucceeded)
                    return ProcessExecutionResult.Success(field.Output ?? string.Empty);
                if (field != null && field.FailureStatus == Yme009ReadStatus.TimedOut)
                    return ProcessExecutionResult.Timeout();
                if (field != null && field.FailureStatus == Yme009ReadStatus.Disconnected)
                    return ProcessExecutionResult.Failure("device not found", "device not found");

                return ProcessExecutionResult.Failure("command failed", "command failed");
            }
        }

        [Test]
        public async Task Should_SkipEnableAndLeaveAtUnconfirmed_When_AdbInterfaceIsPresent()
        {
            var harness = CreateHarness();
            harness.Interface.Presence = Yme009AdbInterfacePresence.ConfirmedPresent;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));

            var result = await harness.Round.RunAsync("SN-PRESENT", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(result.Access.AtConfirmed, Is.False);
            Assert.That(result.Access.Connection.Stage, Is.EqualTo(Yme009ConnectionStage.Formal));
            Assert.That(result.Access.Connection.TransportId, Is.EqualTo("9"));
            Assert.That(result.Access.Connection.IsRevoked, Is.True);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.Empty);
            Assert.That(harness.Adb.Calls, Is.EqualTo(1));
            Assert.That(harness.Interface.Calls, Is.EqualTo(1));
            Assert.That(harness.Interface.LastId, Is.EqualTo("A"));
        }

        [Test]
        public async Task Should_KeepReadyTimeoutUnconfirmed_When_PresentInterfaceNeverBecomesDevice()
        {
            var harness = CreateHarness();
            harness.Interface.Presence = Yme009AdbInterfacePresence.ConfirmedPresent;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "offline", "9"));

            var result = await harness.Round.RunAsync("SN-PRESENT-TIMEOUT", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.ReadyFailed));
            Assert.That(result.Access.AtConfirmed, Is.False);
            Assert.That(result.Access.FormalContextDelivered, Is.False);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.Empty);
            Assert.That(harness.Adb.Calls, Is.GreaterThan(0));
        }

        [Test]
        public async Task Should_RejectMultipleDevicesWithoutClosing_When_PresentInterfaceSeesTwoDevices()
        {
            var harness = CreateHarness();
            harness.Interface.Presence = Yme009AdbInterfacePresence.ConfirmedPresent;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"), new Yme009AdbDevice("OTHER", "device", "8"));

            var result = await harness.Round.RunAsync("SN-PRESENT-MANY", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AssociationFailed));
            Assert.That(result.Access.AtConfirmed, Is.False);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.Empty);
        }

        [Test]
        public async Task Should_RejectInvalidTransportWithoutClosing_When_PresentInterfaceHasNoTransport()
        {
            var harness = CreateHarness();
            harness.Interface.Presence = Yme009AdbInterfacePresence.ConfirmedPresent;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", " "));

            var result = await harness.Round.RunAsync("SN-PRESENT-TID", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AssociationFailed));
            Assert.That(result.Access.AtConfirmed, Is.False);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.Empty);
        }

        [Test]
        public async Task Should_EnableAndConfirmAt_When_AdbInterfaceIsAbsent()
        {
            var harness = CreateHarness();
            harness.Interface.Presence = Yme009AdbInterfacePresence.ConfirmedAbsent;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));

            var result = await harness.Round.RunAsync("SN-ABSENT", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(result.Access.AtConfirmed, Is.True);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(result.Access.Connection.IsRevoked, Is.True);
            Assert.That(result.CleanedUp, Is.True);
            Assert.That(harness.Interface.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task Should_EnableAndConfirmAt_When_AdbInterfaceIsUnknown()
        {
            var harness = CreateHarness();
            harness.Interface.Presence = Yme009AdbInterfacePresence.Unknown;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));

            var result = await harness.Round.RunAsync("SN-UNKNOWN", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(result.Access.AtConfirmed, Is.True);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(string.Join("\n", harness.Ports.Written), Does.Not.Contain(Yme009AtCommands.DisableAdb));
        }

        [Test]
        public async Task Should_StopBeforeReady_When_UnknownInterfaceCannotSendAt()
        {
            var harness = CreateHarness();
            harness.Interface.Presence = Yme009AdbInterfacePresence.Unknown;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("B", "COM4"));

            var result = await harness.Round.RunAsync("SN-UNKNOWN-NOTSENT", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AtNotSent));
            Assert.That(result.Access.AtConfirmed, Is.False);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Adb.Calls, Is.EqualTo(0));
            Assert.That(harness.Ports.Opened, Is.Empty);
        }

        [Test]
        public async Task Should_StopBeforeReady_When_UnknownInterfaceGetsUncertainAt()
        {
            var harness = CreateHarness();
            harness.Interface.Presence = Yme009AdbInterfacePresence.Unknown;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"));
            harness.Ports.Responses.Enqueue("ERROR");

            var result = await harness.Round.RunAsync("SN-UNKNOWN-UNCERTAIN", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AtUncertain));
            Assert.That(result.Access.AtConfirmed, Is.False);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Adb.Calls, Is.EqualTo(0));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
        }

        [Test]
        public async Task Should_FallBackToAt_When_InterfaceCheckThrows()
        {
            var harness = CreateHarness();
            harness.Interface.Error = new InvalidOperationException("usb-broken");
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("A", "COM4"), One("A", "COM5"));
            harness.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "9"));

            var result = await harness.Round.RunAsync("SN-CHECK-EX", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(result.Access.AtConfirmed, Is.True);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(result.Access.Connection.IsRevoked, Is.True);
        }

        [Test]
        public async Task Should_StopBeforeAt_When_InterfaceCheckIsCancelled()
        {
            var harness = CreateHarness();
            harness.Interface.Cancel = true;
            harness.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"));

            var result = await harness.Round.RunAsync("SN-CHECK-CANCEL", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.StoppedBeforeAt));
            Assert.That(result.Access.AtConfirmed, Is.False);
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Ports.Opened, Is.Empty);
            Assert.That(harness.Adb.Calls, Is.EqualTo(0));
        }

        [Test]
        public async Task Should_NotInspectInterface_When_CdcGateTimesOut()
        {
            var harness = CreateHarness();

            var result = await harness.Round.RunAsync("SN-NO-CDC", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.WaitTimedOut));
            Assert.That(result.Access.InitialInterfacePresence, Is.Null);
            Assert.That(harness.Interface.Calls, Is.EqualTo(0));
            Assert.That(harness.Adb.Calls, Is.EqualTo(0));
            Assert.That(harness.Ports.Opened, Is.Empty);
        }

        [Test]
        public async Task Should_KeepInitialInterfacePresence_When_AccessCompletes()
        {
            var present = CreateHarness();
            PreparePresent(present, "10");
            var presentResult = await present.Round.RunAsync("SN-PRESENT", CancellationToken.None);
            Assert.That(presentResult.Access.InitialInterfacePresence, Is.EqualTo(Yme009AdbInterfacePresence.ConfirmedPresent));
            Assert.That(presentResult.Access.AtConfirmed, Is.False);
            Assert.That(present.Ports.Opened, Is.Empty);

            var absent = CreateHarness();
            PrepareUniqueDevice(absent);
            var absentResult = await absent.Round.RunAsync("SN-ABSENT", CancellationToken.None);
            Assert.That(absentResult.Access.InitialInterfacePresence, Is.EqualTo(Yme009AdbInterfacePresence.ConfirmedAbsent));
            Assert.That(absentResult.Access.AtConfirmed, Is.True);

            var unknown = CreateHarness();
            unknown.Interface.Presence = Yme009AdbInterfacePresence.Unknown;
            PrepareUniqueDevice(unknown);
            var unknownResult = await unknown.Round.RunAsync("SN-UNKNOWN", CancellationToken.None);
            Assert.That(unknownResult.Access.InitialInterfacePresence, Is.EqualTo(Yme009AdbInterfacePresence.Unknown));
            Assert.That(unknownResult.Access.AtConfirmed, Is.True);
        }

        [Test]
        public async Task Should_ReissueOnceOnNewTransport_When_PresentShellIsClosed()
        {
            var harness = CreateHarness();
            PreparePresent(harness, "10");
            var reader = new ProbeReader();
            reader.Samples.Enqueue(ClosedSample());
            reader.Samples.Enqueue(SnSample("SN-9"));
            var saved = new List<TestRecord>();
            var round = CreateProbeRound(harness, reader, saved, 31);

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-9", CancellationToken.None);

            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(result.Access.InitialInterfacePresence, Is.EqualTo(Yme009AdbInterfacePresence.ConfirmedPresent));
            Assert.That(result.RecordSaved, Is.True);
            Assert.That(saved[0].DeviceSN, Is.EqualTo("SN-9"));
            Assert.That(saved[0].ActualVersion, Is.EqualTo("SW-1"));
            Assert.That(reader.SnTransports, Is.EqualTo(new[] { "9", "10" }));
            Assert.That(reader.SnConnections[0], Is.Not.SameAs(reader.SnConnections[1]));
            Assert.That(reader.SnConnections[0].TransportId, Is.EqualTo("9"));
            Assert.That(reader.SnConnections[0].IsRevoked, Is.True);
            Assert.That(() => reader.SnConnections[0].BuildDirectedArguments("shell getprop sys.skyroam.osi.sn"), Throws.InvalidOperationException);
            Assert.That(reader.SnUsable, Is.EqualTo(new[] { true, true }));
            Assert.That(reader.ReadTransports, Is.EqualTo(new[] { "10" }));
            Assert.That(reader.SeenPrefetch.Output, Is.EqualTo("SN-9"));
            Assert.That(reader.ReadConnection, Is.SameAs(reader.SnConnections[1]));
            Assert.That(harness.Ports.Opened, Is.EqualTo(new[] { "COM4" }));
            Assert.That(harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(string.Join("\n", harness.Ports.Written), Does.Not.Contain(Yme009AtCommands.DisableAdb));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
            Assert.That(harness.Adb.Calls, Is.EqualTo(2));
        }

        [Test]
        public async Task Should_NotReissue_When_ClosedShellIsNotInitialPresent()
        {
            var absent = await RunClosedWithoutRecovery(Yme009AdbInterfacePresence.ConfirmedAbsent);
            Assert.That(absent.Reader.SnTransports, Is.EqualTo(new[] { "9" }));
            Assert.That(absent.Harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(absent.Result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(absent.Saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.ReadFail));
            Assert.That(absent.Saved[0].SnReadStatus, Is.EqualTo("CommandFailed"));

            var unknown = await RunClosedWithoutRecovery(Yme009AdbInterfacePresence.Unknown);
            Assert.That(unknown.Reader.SnTransports, Is.EqualTo(new[] { "9" }));
            Assert.That(unknown.Harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(unknown.Harness.Adb.Calls, Is.EqualTo(1));
            Assert.That(unknown.Result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
        }

        [Test]
        public async Task Should_NotReissue_When_PresentShellIsTimeoutFailureOrDisconnected()
        {
            var timeout = await RunPresentSample(new Yme009FieldCommandResult(ProcessExecutionResult.Timeout(), Yme009FieldRaw.TimedOut()));
            Assert.That(timeout.Harness.Ports.Opened, Is.Empty);
            Assert.That(timeout.Reader.SnCalls, Is.EqualTo(1));
            Assert.That(timeout.Saved[0].SnReadStatus, Is.EqualTo("TimedOut"));
            Assert.That(timeout.Saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.ReadFail));

            var failed = await RunPresentSample(new Yme009FieldCommandResult(
                ProcessExecutionResult.Failure("Process exited with code 1", "error: device offline", 1),
                Yme009FieldRaw.CommandFailed()));
            Assert.That(failed.Harness.Ports.Opened, Is.Empty);
            Assert.That(failed.Saved[0].SnReadStatus, Is.EqualTo("CommandFailed"));

            var disconnected = await RunPresentSample(new Yme009FieldCommandResult(
                ProcessExecutionResult.Failure("device not found", "device not found", 1),
                Yme009FieldRaw.Disconnected()));
            Assert.That(disconnected.Harness.Ports.Opened, Is.Empty);
            Assert.That(disconnected.Reader.ReadCalls, Is.EqualTo(1));
            Assert.That(disconnected.Saved[0].SnReadStatus, Is.EqualTo("Disconnected"));
        }

        [Test]
        public async Task Should_NotReissueAgain_When_SecondShellIsClosed()
        {
            var harness = CreateHarness();
            PreparePresent(harness, "10");
            var reader = new ProbeReader();
            reader.Samples.Enqueue(ClosedSample());
            reader.Samples.Enqueue(ClosedSample());
            var saved = new List<TestRecord>();
            var round = CreateProbeRound(harness, reader, saved, 32);

            round.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var result = await round.RunAsync("SN-9", CancellationToken.None);

            Assert.That(reader.SnTransports, Is.EqualTo(new[] { "9", "10" }));
            Assert.That(harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(harness.Adb.Calls, Is.EqualTo(2));
            Assert.That(result.Access.Stop, Is.EqualTo(Yme009AccessStop.AccessSucceeded));
            Assert.That(saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.ReadFail));
            Assert.That(saved[0].SnReadStatus, Is.EqualTo("CommandFailed"));
            Assert.That(result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
        }

        [Test]
        public async Task Should_StopAsAccessFailure_When_ReissueAtIsNotConfirmed()
        {
            var notSent = CreateHarness();
            notSent.Interface.Presence = Yme009AdbInterfacePresence.ConfirmedPresent;
            notSent.Discovery.Enqueue(One("A", "COM3"), One("A", "COM3"), One("A", "COM3"), One("B", "COM4"));
            notSent.Adb.Sequence.Enqueue(Query(new Yme009AdbDevice("SER", "device", "9")));
            var notSentReader = new ProbeReader();
            notSentReader.Samples.Enqueue(ClosedSample());
            var notSentRound = CreateProbeRound(notSent, notSentReader, new List<TestRecord>(), 33);
            notSentRound.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var notSentResult = await notSentRound.RunAsync("SN-9", CancellationToken.None);

            Assert.That(notSentResult.Access.Stop, Is.EqualTo(Yme009AccessStop.AtNotSent));
            Assert.That(notSentResult.Access.InitialInterfacePresence, Is.EqualTo(Yme009AdbInterfacePresence.ConfirmedPresent));
            Assert.That(notSent.Adb.Calls, Is.EqualTo(1));
            Assert.That(notSentReader.ReadCalls, Is.EqualTo(0));
            Assert.That(notSentReader.SnConnections[0].IsRevoked, Is.True);
            Assert.That(notSentResult.RecordSaved, Is.False);
            Assert.That(notSentResult.OperatorText, Does.Contain("AT 未发送").And.Contain("未保存检测记录"));
            Assert.That(notSent.Ports.Opened, Is.Empty);

            var uncertain = CreateHarness();
            PreparePresent(uncertain, "10");
            uncertain.Ports.Responses.Enqueue("NO\r\n");
            var uncertainReader = new ProbeReader();
            uncertainReader.Samples.Enqueue(ClosedSample());
            var uncertainRound = CreateProbeRound(uncertain, uncertainReader, new List<TestRecord>(), 34);
            uncertainRound.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var uncertainResult = await uncertainRound.RunAsync("SN-9", CancellationToken.None);

            Assert.That(uncertainResult.Access.Stop, Is.EqualTo(Yme009AccessStop.AtUncertain));
            Assert.That(uncertain.Adb.Calls, Is.EqualTo(1));
            Assert.That(uncertainReader.ReadCalls, Is.EqualTo(0));
            Assert.That(uncertainReader.SnCalls, Is.EqualTo(1));
            Assert.That(uncertain.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(uncertainResult.OperatorText, Does.Contain("AT 结果不确定"));
        }

        [Test]
        public async Task Should_StopBeforeSecondShell_When_SecondReadyFails()
        {
            var multiple = CreateHarness();
            PreparePresent(multiple, null);
            multiple.Adb.Next = Query(new Yme009AdbDevice("SER", "device", "10"), new Yme009AdbDevice("OTHER", "device", "8"));
            var multipleReader = new ProbeReader();
            multipleReader.Samples.Enqueue(ClosedSample());
            var multipleRound = CreateProbeRound(multiple, multipleReader, new List<TestRecord>(), 35);
            multipleRound.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var multipleResult = await multipleRound.RunAsync("SN-9", CancellationToken.None);

            Assert.That(multipleResult.Access.Stop, Is.EqualTo(Yme009AccessStop.AssociationFailed));
            Assert.That(multipleReader.SnCalls, Is.EqualTo(1));
            Assert.That(multipleReader.ReadCalls, Is.EqualTo(0));
            Assert.That(multipleResult.Access.Connection, Is.Not.SameAs(multipleReader.SnConnections[0]));
            Assert.That(multipleResult.Access.Connection.Stage, Is.EqualTo(Yme009ConnectionStage.Temporary));
            Assert.That(multipleResult.RecordSaved, Is.False);

            var invalid = CreateHarness();
            PreparePresent(invalid, "01");
            var invalidReader = new ProbeReader();
            invalidReader.Samples.Enqueue(ClosedSample());
            var invalidRound = CreateProbeRound(invalid, invalidReader, new List<TestRecord>(), 36);
            invalidRound.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var invalidResult = await invalidRound.RunAsync("SN-9", CancellationToken.None);

            Assert.That(invalidResult.Access.Stop, Is.EqualTo(Yme009AccessStop.AssociationFailed));
            Assert.That(invalidReader.ReadCalls, Is.EqualTo(0));
            Assert.That(invalidResult.Access.Connection.Stage, Is.EqualTo(Yme009ConnectionStage.Temporary));

            var timedOut = CreateHarness();
            PreparePresent(timedOut, null);
            var timedReader = new ProbeReader();
            timedReader.Samples.Enqueue(ClosedSample());
            var timedRound = CreateProbeRound(timedOut, timedReader, new List<TestRecord>(), 37);
            timedRound.UseInspection(new Yme009InspectionRequest(3, "SW-1"));
            var timedResult = await timedRound.RunAsync("SN-9", CancellationToken.None);

            Assert.That(timedResult.Access.Stop, Is.EqualTo(Yme009AccessStop.ReadyFailed));
            Assert.That(timedReader.SnCalls, Is.EqualTo(1));
            Assert.That(timedReader.ReadCalls, Is.EqualTo(0));
            Assert.That(timedResult.OperatorText, Does.Contain("ADB 未就绪"));
            Assert.That(timedOut.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
        }

        [Test]
        public async Task Should_ReadSnOnceWithoutRecovery_When_ShellSucceeds()
        {
            var present = await RunPresentSample(SnSample("SN-1"));
            Assert.That(present.Harness.Ports.Opened, Is.Empty);
            Assert.That(present.Reader.SnCalls, Is.EqualTo(1));
            Assert.That(present.Reader.SnTransports, Is.EqualTo(new[] { "9" }));
            Assert.That(present.Harness.Adb.Calls, Is.EqualTo(1));
            Assert.That(present.Saved[0].Result, Is.EqualTo("PASS"));
            Assert.That(present.Result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));

            var blank = await RunPresentSample(new Yme009FieldCommandResult(ProcessExecutionResult.Success(string.Empty), Yme009FieldRaw.Succeeded(string.Empty)));
            Assert.That(blank.Harness.Ports.Opened, Is.Empty);
            Assert.That(blank.Reader.SeenPrefetch.Output, Is.EqualTo(string.Empty));
            Assert.That(blank.Reader.SeenPrefetch.CommandSucceeded, Is.True);
            Assert.That(blank.Saved[0].FailReason, Is.EqualTo(Yme009FailReasonCodes.RequiredValueMissing));

            var absent = await RunInterfaceSample(Yme009AdbInterfacePresence.ConfirmedAbsent, SnSample("SN-1"));
            Assert.That(absent.Harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(absent.Reader.SnCalls, Is.EqualTo(1));
            Assert.That(absent.Harness.Adb.Calls, Is.EqualTo(1));
            Assert.That(absent.Saved[0].Result, Is.EqualTo("PASS"));

            var unknown = await RunInterfaceSample(Yme009AdbInterfacePresence.Unknown, SnSample("SN-1"));
            Assert.That(unknown.Harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(unknown.Reader.SnCalls, Is.EqualTo(1));
            Assert.That(unknown.Result.Close.Disposition, Is.EqualTo(Yme009CloseDisposition.NotAttempted));
        }

        [Test]
        public async Task Should_IgnoreAnotherRetry_When_RecoveryAlreadyUsed()
        {
            var harness = CreateHarness();
            PreparePresent(harness, "10");
            var first = await harness.Coordinator.AccessAsync(CancellationToken.None);
            var second = await harness.Coordinator.RetryReadyAfterShellClosedAsync(first, CancellationToken.None);
            var third = await harness.Coordinator.RetryReadyAfterShellClosedAsync(second, CancellationToken.None);

            Assert.That(second.Connection, Is.Not.SameAs(first.Connection));
            Assert.That(second.Connection.TransportId, Is.EqualTo("10"));
            Assert.That(first.Connection.TransportId, Is.EqualTo("9"));
            Assert.That(first.Connection.IsRevoked, Is.True);
            Assert.That(third.Connection, Is.SameAs(second.Connection));
            Assert.That(second.Connection.IsRevoked, Is.False);
            Assert.That(harness.Ports.Written, Is.EqualTo(new[] { Yme009AtCommands.EnableAdb + "\r\n" }));
            Assert.That(harness.Adb.Calls, Is.EqualTo(2));
        }

        private static Harness CreateHarness()
        {
            var clock = new ManualClock { UtcNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
            var delay = new AdvancingDelay(clock);
            var discovery = new ScriptedDiscovery();
            var ports = new ScriptedPorts();
            var adb = new ScriptedAdb();
            var timing = new Yme009AccessTiming(
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(3),
                TimeSpan.FromSeconds(15),
                TimeSpan.FromSeconds(1));
            var logging = Mock.Of<ILoggingService>();
            var usb = new ScriptedInterface();
            var at = new Yme009AtAdbSwitch(discovery, ports, clock, delay, timing.AtReadBudget);
            var coordinator = new Yme009DeviceAccessCoordinator(
                discovery, at, adb, logging, timing, clock, delay, usb);
            return new Harness
            {
                Discovery = discovery,
                Ports = ports,
                Adb = adb,
                Interface = usb,
                Coordinator = coordinator,
                Round = new Yme009RoundCoordinator(coordinator, logging)
            };
        }

        private static Harness CreateLoggedHarness()
        {
            var clock = new ManualClock { UtcNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
            var delay = new AdvancingDelay(clock);
            var discovery = new ScriptedDiscovery();
            var ports = new ScriptedPorts();
            var adb = new ScriptedAdb();
            var timing = new Yme009AccessTiming(
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(3),
                TimeSpan.FromSeconds(15),
                TimeSpan.FromSeconds(1));
            var lines = new List<string>();
            var logging = new Mock<ILoggingService>();
            logging.Setup(item => item.LogInfo(It.IsAny<string>())).Callback<string>(lines.Add);
            logging.Setup(item => item.LogWarning(It.IsAny<string>())).Callback<string>(lines.Add);
            logging.Setup(item => item.LogError(It.IsAny<string>(), It.IsAny<Exception>()))
                .Callback<string, Exception>((message, _) => lines.Add(message));
            var scope = new Yme009RoundLogScope();
            var usb = new ScriptedInterface();
            var at = new Yme009AtAdbSwitch(discovery, ports, clock, delay, timing.AtReadBudget, logging.Object, scope);
            var coordinator = new Yme009DeviceAccessCoordinator(
                discovery, at, adb, logging.Object, timing, clock, delay, usb, scope);
            return new Harness
            {
                Discovery = discovery,
                Ports = ports,
                Adb = adb,
                Interface = usb,
                Coordinator = coordinator,
                Round = new Yme009RoundCoordinator(coordinator, logging.Object, scope),
                Lines = lines
            };
        }

        private static Yme009CdcScan One(string identity, string port)
        {
            return Yme009CdcScan.Found(new[] { new Yme009CdcCandidate(identity, port) });
        }

        private static Yme009AdbQueryResult Query(params Yme009AdbDevice[] devices)
        {
            return new Yme009AdbQueryResult(true, devices);
        }

        private const string OkResponse = "SIMO AT COMMAND RESULT:\r\nOK\r\n";

        private sealed class Harness
        {
            public ScriptedDiscovery Discovery { get; set; }

            public ScriptedPorts Ports { get; set; }

            public ScriptedAdb Adb { get; set; }

            public ScriptedInterface Interface { get; set; }

            public Yme009DeviceAccessCoordinator Coordinator { get; set; }

            public Yme009RoundCoordinator Round { get; set; }

            public List<string> Lines { get; set; }
        }

        private sealed class ManualClock : IYme009Clock
        {
            public DateTime UtcNow { get; set; }
        }

        private sealed class AdvancingDelay : IYme009AsyncDelay
        {
            private readonly ManualClock _clock;

            public AdvancingDelay(ManualClock clock)
            {
                _clock = clock;
            }

            public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _clock.UtcNow = _clock.UtcNow.Add(delay);
                return Task.CompletedTask;
            }
        }

        private sealed class ScriptedDiscovery : IYme009CdcDiscovery
        {
            private readonly Queue<Yme009CdcScan> _scans = new Queue<Yme009CdcScan>();

            public Exception ThrowNext { get; set; }

            public void Enqueue(params Yme009CdcScan[] scans)
            {
                for (var i = 0; i < scans.Length; i++)
                    _scans.Enqueue(scans[i]);
            }

            public Task<Yme009CdcScan> DiscoverAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ThrowNext != null)
                {
                    var error = ThrowNext;
                    ThrowNext = null;
                    throw error;
                }

                if (_scans.Count == 0)
                    return Task.FromResult(Yme009CdcScan.Found(Array.Empty<Yme009CdcCandidate>()));

                return Task.FromResult(_scans.Dequeue());
            }
        }

        private sealed class ScriptedPorts : IYme009SerialPortFactory
        {
            public readonly List<string> Opened = new List<string>();
            public readonly List<string> Written = new List<string>();
            public readonly Queue<string> Responses = new Queue<string>();
            public int Live { get; private set; }

            public int ThrowOnOpenNumber { get; set; }

            public IYme009SerialPortSession Open(string portName)
            {
                if (ThrowOnOpenNumber > 0 && Opened.Count + 1 == ThrowOnOpenNumber)
                    throw new InvalidOperationException("open-denied");

                if (Live != 0)
                    throw new InvalidOperationException("上一次串口尚未释放");

                Live++;
                Opened.Add(portName);
                var response = Responses.Count == 0 ? OkResponse : Responses.Dequeue();
                return new Session(this, response);
            }

            private sealed class Session : IYme009SerialPortSession
            {
                private readonly ScriptedPorts _owner;
                private readonly string _response;
                private bool _disposed;

                public Session(ScriptedPorts owner, string response)
                {
                    _owner = owner;
                    _response = response;
                }

                public void Write(string text)
                {
                    if (_disposed)
                        throw new ObjectDisposedException("port");

                    _owner.Written.Add(text ?? string.Empty);
                }

                public string ReadExisting()
                {
                    if (_disposed)
                        throw new ObjectDisposedException("port");

                    return _response;
                }

                public void Dispose()
                {
                    if (_disposed)
                        return;

                    _disposed = true;
                    _owner.Live--;
                }
            }
        }

        private sealed class ScriptedAdb : IYme009AdbDeviceQuery
        {
            public readonly Queue<Yme009AdbQueryResult> Sequence = new Queue<Yme009AdbQueryResult>();
            public Yme009AdbQueryResult Next = Query();
            public int Calls;
            public Action<CancellationToken> OnQuery;

            public Task<Yme009AdbQueryResult> QueryAsync(CancellationToken cancellationToken)
            {
                Calls++;
                OnQuery?.Invoke(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (Sequence.Count > 0)
                    return Task.FromResult(Sequence.Dequeue());

                return Task.FromResult(Next);
            }
        }

        private sealed class ScriptedInterface : IYme009AdbInterfaceCheck
        {
            public Yme009AdbInterfacePresence Presence { get; set; } = Yme009AdbInterfacePresence.ConfirmedAbsent;

            public int Calls { get; private set; }

            public Exception Error { get; set; }

            public bool Cancel { get; set; }

            public string LastId { get; private set; }

            public Yme009AdbInterfaceInspectionResult Inspect(string cdcInstanceId, CancellationToken cancellationToken)
            {
                Calls++;
                LastId = cdcInstanceId;
                cancellationToken.ThrowIfCancellationRequested();
                if (Cancel)
                    throw new OperationCanceledException();
                if (Error != null)
                    throw Error;
                if (Presence == Yme009AdbInterfacePresence.ConfirmedPresent)
                    return Yme009AdbInterfaceInspectionResult.Present(@"USB\VID_1&PID_2\BOARD");
                if (Presence == Yme009AdbInterfacePresence.ConfirmedAbsent)
                    return Yme009AdbInterfaceInspectionResult.Absent(@"USB\VID_1&PID_2\BOARD");

                return Yme009AdbInterfaceInspectionResult.Unknown(Yme009AdbInterfaceUnknownReason.StartNodeNotFound, 13);
            }
        }
    }
}
