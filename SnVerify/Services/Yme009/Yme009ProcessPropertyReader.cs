using System;
using System.Threading;
using System.Threading.Tasks;
using SnVerify.Domain.Product;
using SnVerify.Services.Adb;
using SnVerify.Services.Logging;

namespace SnVerify.Services.Yme009
{
    /// <summary>
    /// 通过正式连接上下文读取七项属性。超时沿用现有 YME009 adb devices 查询的 15 秒进程预算，不是已确认的协议时限。
    /// </summary>
    public sealed class Yme009ProcessPropertyReader : IYme009PropertyReader
    {
        public const int CommandTimeoutMilliseconds = 15000;

        private readonly string _adbPath;
        private readonly IProcessRunner _runner;
        private readonly IYme009AdbDeviceQuery _devices;
        private readonly ILoggingService _logging;
        private readonly Yme009RoundLogScope _scope;

        public Yme009ProcessPropertyReader(
            string adbPath,
            IProcessRunner runner,
            IYme009AdbDeviceQuery devices,
            ILoggingService logging,
            Yme009RoundLogScope scope = null)
        {
            _adbPath = string.IsNullOrWhiteSpace(adbPath) ? "adb" : adbPath;
            _runner = runner ?? throw new ArgumentNullException(nameof(runner));
            _devices = devices ?? throw new ArgumentNullException(nameof(devices));
            _logging = logging ?? throw new ArgumentNullException(nameof(logging));
            _scope = scope;
        }

        public Task<Yme009RawAttributeSet> ReadAsync(Yme009DeviceConnection connection, CancellationToken cancellationToken)
        {
            return ReadCoreAsync(connection, null, cancellationToken);
        }

        public Task<Yme009RawAttributeSet> ReadAsync(
            Yme009DeviceConnection connection,
            Yme009FieldRaw prefetchedDeviceSn,
            CancellationToken cancellationToken)
        {
            if (prefetchedDeviceSn == null)
                throw new ArgumentNullException(nameof(prefetchedDeviceSn));

            return ReadCoreAsync(connection, prefetchedDeviceSn, cancellationToken);
        }

        public Task<Yme009FieldCommandResult> ReadDeviceSnAsync(Yme009DeviceConnection connection, CancellationToken cancellationToken)
        {
            RequireFormal(connection);
            return ReadDefinedFieldAsync(connection, Yme009AttributeCatalog.Get(Yme009FieldKind.DeviceSn), cancellationToken);
        }

        private async Task<Yme009RawAttributeSet> ReadCoreAsync(
            Yme009DeviceConnection connection,
            Yme009FieldRaw prefetchedDeviceSn,
            CancellationToken cancellationToken)
        {
            RequireFormal(connection);
            var definitions = Yme009AttributeCatalog.All;
            if (definitions.Count != 7 || definitions[0].Kind != Yme009FieldKind.DeviceSn)
                throw new InvalidOperationException("七项属性目录的首项必须是设备 SN。");

            var fields = new Yme009FieldRaw[definitions.Count];
            var disconnected = false;
            var start = 0;
            if (prefetchedDeviceSn != null)
            {
                fields[0] = prefetchedDeviceSn;
                if (!prefetchedDeviceSn.CommandSucceeded
                    && prefetchedDeviceSn.FailureStatus == Yme009ReadStatus.Disconnected)
                {
                    disconnected = true;
                }

                start = 1;
            }

            for (var i = start; i < definitions.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (disconnected || !connection.AllowsBusinessUse)
                {
                    fields[i] = Yme009FieldRaw.Disconnected();
                    LogField(definitions[i], fields[i]);
                    continue;
                }

                var read = await ReadDefinedFieldAsync(connection, definitions[i], cancellationToken).ConfigureAwait(false);
                fields[i] = read.Field;
                if (!read.Field.CommandSucceeded && read.Field.FailureStatus == Yme009ReadStatus.Disconnected)
                    disconnected = true;
            }

            return new Yme009RawAttributeSet(fields[0], fields[1], fields[2], fields[3], fields[4], fields[5], fields[6]);
        }

        private async Task<Yme009FieldCommandResult> ReadDefinedFieldAsync(
            Yme009DeviceConnection connection,
            Yme009AttributeDefinition definition,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var arguments = connection.BuildDirectedArguments("shell getprop " + definition.PropertyKey);
            var result = await _runner.RunAsync(_adbPath, arguments, CommandTimeoutMilliseconds, cancellationToken).ConfigureAwait(false);
            var field = await MapFieldAsync(result, connection, cancellationToken).ConfigureAwait(false);
            LogField(definition, field);
            return new Yme009FieldCommandResult(result, field);
        }

        private async Task<Yme009FieldRaw> MapFieldAsync(
            ProcessExecutionResult result,
            Yme009DeviceConnection connection,
            CancellationToken cancellationToken)
        {
            if (Yme009ShellCommandEvidence.IsTechnicalSuccess(result))
                return Yme009FieldRaw.Succeeded(Yme009AttributeParser.StripTrailingLineEndings(result.StandardOutput));

            if (result != null && result.IsTimeout)
                return Yme009FieldRaw.TimedOut();

            if (ReportsTransportMissing(result) || await TransportAbsentAsync(connection, cancellationToken).ConfigureAwait(false))
                return Yme009FieldRaw.Disconnected();

            return Yme009FieldRaw.CommandFailed();
        }

        private async Task<bool> TransportAbsentAsync(Yme009DeviceConnection connection, CancellationToken cancellationToken)
        {
            var query = await _devices.QueryAsync(cancellationToken).ConfigureAwait(false);
            if (query == null || !query.QuerySucceeded)
                return false;

            var devices = query.Devices;
            for (var i = 0; i < devices.Count; i++)
            {
                if (string.Equals(devices[i].TransportId.Trim(), connection.TransportId, StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        private static bool ReportsTransportMissing(ProcessExecutionResult result)
        {
            if (result == null)
                return false;
            return ContainsNotFound(result.ErrorMessage)
                || ContainsNotFound(result.StandardError)
                || ContainsNotFound(result.StandardOutput);
        }

        private static bool ContainsNotFound(string text)
        {
            return !string.IsNullOrEmpty(text)
                && text.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void RequireFormal(Yme009DeviceConnection connection)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));
            if (!connection.AllowsBusinessUse)
                throw new InvalidOperationException("正式连接上下文不可用，不能读取业务属性。");
        }

        private void LogField(Yme009AttributeDefinition definition, Yme009FieldRaw field)
        {
            _logging.LogInfo(Yme009AccessLog.Line(
                _scope,
                "属性读取 " + definition.PropertyKey + "，状态=" + field.FailureStatus + "，命令成功=" + field.CommandSucceeded));
        }
    }
}
