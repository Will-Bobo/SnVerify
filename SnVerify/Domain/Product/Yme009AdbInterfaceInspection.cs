using System;
using System.Collections.Generic;
using System.Threading;

namespace SnVerify.Domain.Product
{
    public enum Yme009AdbInterfacePresence
    {
        ConfirmedPresent = 0,
        ConfirmedAbsent = 1,
        Unknown = 2
    }

    /// <summary>
    /// 只有 Unknown 使用非 None 值。Present 和 Absent 都是完整检查后的确定结果。
    /// </summary>
    public enum Yme009AdbInterfaceUnknownReason
    {
        None = 0,
        StartNodeNotFound = 1,
        ParentChainFailed = 2,
        CompositeParentNotFound = 3,
        ChildEnumerationFailed = 4,
        CompatibleIdsUnreadable = 5,
        ParentWalkLimitReached = 6,
        Unexpected = 7
    }

    /// <summary>
    /// 一次 ADB USB 接口检查的结果。不是 ADB Ready。
    /// </summary>
    public sealed class Yme009AdbInterfaceInspectionResult
    {
        private Yme009AdbInterfaceInspectionResult(
            Yme009AdbInterfacePresence presence,
            Yme009AdbInterfaceUnknownReason unknownReason,
            int nativeStatus,
            string compositeParentInstanceId)
        {
            Presence = presence;
            UnknownReason = unknownReason;
            NativeStatus = nativeStatus;
            CompositeParentInstanceId = compositeParentInstanceId ?? string.Empty;
        }

        public Yme009AdbInterfacePresence Presence { get; }

        public Yme009AdbInterfaceUnknownReason UnknownReason { get; }

        public int NativeStatus { get; }

        public string CompositeParentInstanceId { get; }

        public static Yme009AdbInterfaceInspectionResult Present(string compositeParentInstanceId)
        {
            return new Yme009AdbInterfaceInspectionResult(
                Yme009AdbInterfacePresence.ConfirmedPresent,
                Yme009AdbInterfaceUnknownReason.None,
                0,
                compositeParentInstanceId);
        }

        public static Yme009AdbInterfaceInspectionResult Absent(string compositeParentInstanceId)
        {
            return new Yme009AdbInterfaceInspectionResult(
                Yme009AdbInterfacePresence.ConfirmedAbsent,
                Yme009AdbInterfaceUnknownReason.None,
                0,
                compositeParentInstanceId);
        }

        public static Yme009AdbInterfaceInspectionResult Unknown(Yme009AdbInterfaceUnknownReason reason, int nativeStatus)
        {
            return new Yme009AdbInterfaceInspectionResult(
                Yme009AdbInterfacePresence.Unknown,
                reason,
                nativeStatus,
                string.Empty);
        }
    }

    /// <summary>
    /// 一次 PnP 关系读取。失败时保留 Windows CONFIGRET。本地保护停止使用负数，不是 CONFIGRET。
    /// </summary>
    public struct Yme009UsbRelationRead<T>
    {
        public Yme009UsbRelationRead(bool succeeded, T value, int nativeStatus)
        {
            Succeeded = succeeded;
            Value = value;
            NativeStatus = nativeStatus;
        }

        public bool Succeeded { get; }

        public T Value { get; }

        public int NativeStatus { get; }

        public static Yme009UsbRelationRead<T> Success(T value)
        {
            return new Yme009UsbRelationRead<T>(true, value, 0);
        }

        public static Yme009UsbRelationRead<T> Failure(int nativeStatus)
        {
            return new Yme009UsbRelationRead<T>(false, default(T), nativeStatus);
        }
    }

    /// <summary>
    /// 按实例 ID 读取 PnP 关系。只提供原始关系和属性，不判断 ADB 接口。
    /// </summary>
    public interface IYme009UsbRelationReader
    {
        Yme009UsbRelationRead<string> Locate(string instanceId);

        /// <summary>成功且值为空白表示没有更上一级父节点。</summary>
        Yme009UsbRelationRead<string> Parent(string instanceId);

        /// <summary>成功表示子节点链表已经完整结束。调用方不得把失败当成空列表。</summary>
        Yme009UsbRelationRead<IReadOnlyList<string>> Children(string instanceId);

        /// <summary>服务名只供定位复合父节点，不是 ADB 接口的身份。</summary>
        Yme009UsbRelationRead<string> Service(string instanceId);

        /// <summary>Compatible IDs 是必要属性。属性不存在或类型不符必须失败，不能返回空列表。</summary>
        Yme009UsbRelationRead<IReadOnlyList<string>> CompatibleIds(string instanceId);
    }

    /// <summary>
    /// 从 CDC 接口实例 ID 沿父链定位 USB 复合父节点，再按子接口 Compatible IDs 得到三值。
    /// 不打开串口，不发送 AT，不查询 adb。
    /// usbccgp 和无 MI 后缀的 USB\VID_…&amp;PID_… 只用于定位父节点，不是指定厂商或产品。
    /// </summary>
    public static class Yme009AdbInterfaceInspector
    {
        public const string CompositeParentService = "usbccgp";

        public const int MaxParentHops = 16;

        public const int MaxChildNodes = 64;

        public const int LocalGuardStatus = -1;

        private const string ClassField = "Class_FF";
        private const string SubClassField = "SubClass_42";
        private const string ProtocolField = "Prot_01";

        public static bool MatchesCompatibleId(string compatibleId)
        {
            return !string.IsNullOrWhiteSpace(compatibleId)
                && ContainsField(compatibleId, ClassField)
                && ContainsField(compatibleId, SubClassField)
                && ContainsField(compatibleId, ProtocolField);
        }

        public static bool IsCompositeParentLocation(string instanceId, string service)
        {
            if (!string.IsNullOrWhiteSpace(service)
                && string.Equals(service.Trim(), CompositeParentService, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return IsUsbDeviceWithoutInterfaceSuffix(instanceId);
        }

        public static Yme009AdbInterfaceInspectionResult Inspect(
            string interfaceInstanceId,
            IYme009UsbRelationReader reader,
            CancellationToken cancellationToken)
        {
            if (interfaceInstanceId == null)
                throw new ArgumentNullException(nameof(interfaceInstanceId));
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));

            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(interfaceInstanceId))
                return Yme009AdbInterfaceInspectionResult.Unknown(Yme009AdbInterfaceUnknownReason.StartNodeNotFound, 0);

            var start = reader.Locate(interfaceInstanceId);
            if (!start.Succeeded || string.IsNullOrWhiteSpace(start.Value))
            {
                return Yme009AdbInterfaceInspectionResult.Unknown(
                    Yme009AdbInterfaceUnknownReason.StartNodeNotFound,
                    start.NativeStatus);
            }

            var current = start.Value;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
            for (var hop = 0; hop < MaxParentHops; hop++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parent = reader.Parent(current);
                if (!parent.Succeeded)
                {
                    return Yme009AdbInterfaceInspectionResult.Unknown(
                        Yme009AdbInterfaceUnknownReason.ParentChainFailed,
                        parent.NativeStatus);
                }

                if (string.IsNullOrWhiteSpace(parent.Value))
                {
                    return Yme009AdbInterfaceInspectionResult.Unknown(
                        Yme009AdbInterfaceUnknownReason.CompositeParentNotFound,
                        0);
                }

                if (!seen.Add(parent.Value))
                {
                    return Yme009AdbInterfaceInspectionResult.Unknown(
                        Yme009AdbInterfaceUnknownReason.ParentChainFailed,
                        0);
                }

                var service = reader.Service(parent.Value);
                var serviceName = service.Succeeded ? service.Value : null;
                if (IsCompositeParentLocation(parent.Value, serviceName))
                    return ClassifyChildren(parent.Value, reader, cancellationToken);

                current = parent.Value;
            }

            return Yme009AdbInterfaceInspectionResult.Unknown(
                Yme009AdbInterfaceUnknownReason.ParentWalkLimitReached,
                0);
        }

        private static Yme009AdbInterfaceInspectionResult ClassifyChildren(
            string compositeParentInstanceId,
            IYme009UsbRelationReader reader,
            CancellationToken cancellationToken)
        {
            var children = reader.Children(compositeParentInstanceId);
            if (!children.Succeeded || children.Value == null)
            {
                return Yme009AdbInterfaceInspectionResult.Unknown(
                    Yme009AdbInterfaceUnknownReason.ChildEnumerationFailed,
                    children.NativeStatus);
            }

            if (children.Value.Count > MaxChildNodes)
            {
                return Yme009AdbInterfaceInspectionResult.Unknown(
                    Yme009AdbInterfaceUnknownReason.ChildEnumerationFailed,
                    LocalGuardStatus);
            }

            var matched = false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < children.Value.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var child = children.Value[i];
                if (string.IsNullOrWhiteSpace(child) || !seen.Add(child))
                {
                    return Yme009AdbInterfaceInspectionResult.Unknown(
                        Yme009AdbInterfaceUnknownReason.ChildEnumerationFailed,
                        LocalGuardStatus);
                }

                var compatibleIds = reader.CompatibleIds(child);
                if (!compatibleIds.Succeeded || compatibleIds.Value == null)
                {
                    return Yme009AdbInterfaceInspectionResult.Unknown(
                        Yme009AdbInterfaceUnknownReason.CompatibleIdsUnreadable,
                        compatibleIds.NativeStatus);
                }

                if (HasMatch(compatibleIds.Value))
                    matched = true;
            }

            return matched
                ? Yme009AdbInterfaceInspectionResult.Present(compositeParentInstanceId)
                : Yme009AdbInterfaceInspectionResult.Absent(compositeParentInstanceId);
        }

        private static bool HasMatch(IReadOnlyList<string> compatibleIds)
        {
            for (var i = 0; i < compatibleIds.Count; i++)
            {
                if (MatchesCompatibleId(compatibleIds[i]))
                    return true;
            }

            return false;
        }

        private static bool IsUsbDeviceWithoutInterfaceSuffix(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId)
                || instanceId.IndexOf("USB\\", StringComparison.OrdinalIgnoreCase) != 0
                || instanceId.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return instanceId.IndexOf("VID_", StringComparison.OrdinalIgnoreCase) >= 0
                && instanceId.IndexOf("PID_", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool ContainsField(string value, string field)
        {
            var index = 0;
            while (index < value.Length)
            {
                var found = value.IndexOf(field, index, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                    return false;

                var end = found + field.Length;
                var boundedBefore = found == 0 || value[found - 1] == '\\' || value[found - 1] == '&';
                var boundedAfter = end == value.Length || value[end] == '\\' || value[end] == '&';
                if (boundedBefore && boundedAfter)
                    return true;

                index = found + 1;
            }

            return false;
        }
    }
}
