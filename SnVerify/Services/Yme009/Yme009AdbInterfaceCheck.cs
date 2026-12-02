using System;
using System.Threading;
using SnVerify.Domain.Product;
using SnVerify.Services.Logging;

namespace SnVerify.Services.Yme009
{
    /// <summary>
    /// 每次检查都使用新的 PnP 读取器，避免上一轮缓存的设备节点被复用。
    /// 取消继续向上抛出。其他异常按 Unknown 返回，由调用方回退到 AT。
    /// </summary>
    public sealed class Yme009AdbInterfaceCheck : IYme009AdbInterfaceCheck
    {
        private readonly Func<IYme009UsbRelationReader> _createReader;
        private readonly ILoggingService _logging;

        public Yme009AdbInterfaceCheck(Func<IYme009UsbRelationReader> createReader, ILoggingService logging)
        {
            _createReader = createReader ?? throw new ArgumentNullException(nameof(createReader));
            _logging = logging ?? throw new ArgumentNullException(nameof(logging));
        }

        public Yme009AdbInterfaceInspectionResult Inspect(string cdcInstanceId, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reader = _createReader();
                if (reader == null)
                {
                    return Yme009AdbInterfaceInspectionResult.Unknown(
                        Yme009AdbInterfaceUnknownReason.Unexpected,
                        0);
                }

                return Yme009AdbInterfaceInspector.Inspect(cdcInstanceId, reader, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logging.LogError("YME009 ADB USB 接口检查出现未预期异常，改为发送 AT。", ex);
                return Yme009AdbInterfaceInspectionResult.Unknown(
                    Yme009AdbInterfaceUnknownReason.Unexpected,
                    0);
            }
        }
    }
}
