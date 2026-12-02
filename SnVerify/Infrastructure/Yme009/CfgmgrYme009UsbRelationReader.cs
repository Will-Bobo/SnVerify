using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using SnVerify.Domain.Product;

namespace SnVerify.Infrastructure.Yme009
{
    /// <summary>
    /// 用 cfgmgr32 读取父链、子节点和 Compatible IDs。
    /// 不判断三值，不使用 FriendlyName、接口号或固定 PID。
    /// </summary>
    public sealed class CfgmgrYme009UsbRelationReader : IYme009UsbRelationReader
    {
        internal const int MaxChildNodes = 64;
        internal const int NoSuchDevNode = 0x0D;

        private const int CrSuccess = 0;
        private const int CrBufferSmall = 0x1A;
        private const int CrNoSuchValue = 0x25;
        private const int DevPropTypeString = 0x12;
        private const int DevPropTypeStringList = 0x2012;
        private const int LocateNormal = 0;
        private const int InitialPropertyBytes = 512;
        private const int MaximumPropertyBytes = 1024 * 1024;
        private const uint CompatibleIdsProperty = 4;
        private const uint ServiceProperty = 6;

        private static readonly Guid DevicePropertyGuid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0");

        private readonly Dictionary<string, uint> _devices = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

        public Yme009UsbRelationRead<string> Locate(string instanceId)
        {
            if (instanceId == null)
                throw new ArgumentNullException(nameof(instanceId));

            var status = CM_Locate_DevNodeW(out var device, instanceId, LocateNormal);
            if (status != CrSuccess)
                return Yme009UsbRelationRead<string>.Failure(status);

            _devices[instanceId] = device;
            return Yme009UsbRelationRead<string>.Success(instanceId);
        }

        public Yme009UsbRelationRead<string> Parent(string instanceId)
        {
            if (!TryGetDevice(instanceId, out var device, out var status))
                return Yme009UsbRelationRead<string>.Failure(status);

            status = CM_Get_Parent(out var parent, device, 0);
            if (status == NoSuchDevNode)
                return Yme009UsbRelationRead<string>.Success(null);

            if (status != CrSuccess)
                return Yme009UsbRelationRead<string>.Failure(status);

            var parentId = ReadInstanceId(parent);
            if (!parentId.Succeeded || string.IsNullOrWhiteSpace(parentId.Value))
            {
                return Yme009UsbRelationRead<string>.Failure(
                    parentId.NativeStatus == 0 ? Yme009AdbInterfaceInspector.LocalGuardStatus : parentId.NativeStatus);
            }

            _devices[parentId.Value] = parent;
            return Yme009UsbRelationRead<string>.Success(parentId.Value);
        }

        public Yme009UsbRelationRead<IReadOnlyList<string>> Children(string instanceId)
        {
            if (!TryGetDevice(instanceId, out var device, out var status))
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(status);

            status = CM_Get_Child(out var child, device, 0);
            if (Classify(status) == RelationKind.End)
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Success(Array.Empty<string>());

            if (Classify(status) == RelationKind.Failed)
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(status);

            var current = child;
            var finished = false;
            return CollectChildren(() =>
            {
                if (finished)
                    return Yme009UsbRelationRead<string>.Success(null);

                var id = ReadInstanceId(current);
                if (!id.Succeeded || string.IsNullOrWhiteSpace(id.Value))
                {
                    return Yme009UsbRelationRead<string>.Failure(
                        id.NativeStatus == 0 ? Yme009AdbInterfaceInspector.LocalGuardStatus : id.NativeStatus);
                }

                _devices[id.Value] = current;
                var sibling = CM_Get_Sibling(out var next, current, 0);
                if (Classify(sibling) == RelationKind.End)
                {
                    finished = true;
                    return Yme009UsbRelationRead<string>.Success(id.Value);
                }

                if (Classify(sibling) != RelationKind.Node)
                    return Yme009UsbRelationRead<string>.Failure(sibling);

                current = next;
                return Yme009UsbRelationRead<string>.Success(id.Value);
            });
        }

        public Yme009UsbRelationRead<string> Service(string instanceId)
        {
            if (!TryGetDevice(instanceId, out var device, out var status))
                return Yme009UsbRelationRead<string>.Failure(status);

            var property = ReadProperty(device, PropertyKey(ServiceProperty));
            if (!property.Succeeded)
            {
                return property.NativeStatus == CrNoSuchValue
                    ? Yme009UsbRelationRead<string>.Success(string.Empty)
                    : Yme009UsbRelationRead<string>.Failure(property.NativeStatus);
            }

            if (property.PropertyType != DevPropTypeString)
                return Yme009UsbRelationRead<string>.Failure(Yme009AdbInterfaceInspector.LocalGuardStatus);

            return Yme009UsbRelationRead<string>.Success(DecodeString(property.Data));
        }

        public Yme009UsbRelationRead<IReadOnlyList<string>> CompatibleIds(string instanceId)
        {
            if (!TryGetDevice(instanceId, out var device, out var status))
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(status);

            var property = ReadProperty(device, PropertyKey(CompatibleIdsProperty));
            if (!property.Succeeded)
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(property.NativeStatus);

            return InterpretCompatibleIds(property.PropertyType, property.Data);
        }

        internal static RelationKind Classify(int configRet)
        {
            if (configRet == CrSuccess)
                return RelationKind.Node;

            return configRet == NoSuchDevNode ? RelationKind.End : RelationKind.Failed;
        }

        internal static Yme009UsbRelationRead<IReadOnlyList<string>> CollectChildren(Func<Yme009UsbRelationRead<string>> readNext)
        {
            if (readNext == null)
                throw new ArgumentNullException(nameof(readNext));

            var children = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                var step = readNext();
                if (!step.Succeeded)
                    return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(step.NativeStatus);

                if (step.Value == null)
                    return Yme009UsbRelationRead<IReadOnlyList<string>>.Success(children);

                if (string.IsNullOrWhiteSpace(step.Value)
                    || children.Count == MaxChildNodes
                    || !seen.Add(step.Value))
                {
                    return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(Yme009AdbInterfaceInspector.LocalGuardStatus);
                }

                children.Add(step.Value);
            }
        }

        internal static Yme009UsbRelationRead<IReadOnlyList<string>> InterpretCompatibleIds(int propertyType, byte[] data)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            if ((data.Length & 1) != 0)
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(Yme009AdbInterfaceInspector.LocalGuardStatus);

            if (propertyType == DevPropTypeString)
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Success(new[] { DecodeString(data) });

            if (propertyType != DevPropTypeStringList)
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(Yme009AdbInterfaceInspector.LocalGuardStatus);

            var text = Encoding.Unicode.GetString(data);
            return Yme009UsbRelationRead<IReadOnlyList<string>>.Success(
                text.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries));
        }

        private bool TryGetDevice(string instanceId, out uint device, out int status)
        {
            if (instanceId == null)
                throw new ArgumentNullException(nameof(instanceId));

            if (_devices.TryGetValue(instanceId, out device))
            {
                status = CrSuccess;
                return true;
            }

            var located = Locate(instanceId);
            status = located.NativeStatus;
            if (!located.Succeeded || !_devices.TryGetValue(instanceId, out device))
            {
                device = 0;
                if (status == CrSuccess)
                    status = NoSuchDevNode;

                return false;
            }

            return true;
        }

        private static Yme009UsbRelationRead<string> ReadInstanceId(uint device)
        {
            var characters = 0;
            var sizeStatus = CM_Get_Device_ID_Size(ref characters, device, 0);
            if (sizeStatus != CrSuccess || characters <= 0)
            {
                return Yme009UsbRelationRead<string>.Failure(
                    sizeStatus == CrSuccess ? Yme009AdbInterfaceInspector.LocalGuardStatus : sizeStatus);
            }

            var buffer = new char[characters + 1];
            var status = CM_Get_Device_IDW(device, buffer, buffer.Length, 0);
            if (status != CrSuccess)
                return Yme009UsbRelationRead<string>.Failure(status);

            return Yme009UsbRelationRead<string>.Success(new string(buffer, 0, characters));
        }

        private static PropertyRead ReadProperty(uint device, DevPropKey key)
        {
            var size = InitialPropertyBytes;
            var buffer = new byte[size];
            var status = CM_Get_DevNode_PropertyW(device, ref key, out var propertyType, buffer, ref size, 0);
            if (status == CrBufferSmall)
            {
                if (size <= 0 || size > MaximumPropertyBytes)
                    return PropertyRead.Failure(status);

                buffer = new byte[size];
                status = CM_Get_DevNode_PropertyW(device, ref key, out propertyType, buffer, ref size, 0);
            }

            if (status != CrSuccess)
                return PropertyRead.Failure(status);

            if (size < 0 || size > buffer.Length || (size & 1) != 0)
                return PropertyRead.Failure(Yme009AdbInterfaceInspector.LocalGuardStatus);

            if (size == buffer.Length)
                return PropertyRead.Success(propertyType, buffer);

            var exact = new byte[size];
            Buffer.BlockCopy(buffer, 0, exact, 0, size);
            return PropertyRead.Success(propertyType, exact);
        }

        private static string DecodeString(byte[] data)
        {
            return Encoding.Unicode.GetString(data).TrimEnd('\0');
        }

        private static DevPropKey PropertyKey(uint pid)
        {
            return new DevPropKey { Fmtid = DevicePropertyGuid, Pid = pid };
        }

        internal enum RelationKind
        {
            Node = 0,
            End = 1,
            Failed = 2
        }

        private struct PropertyRead
        {
            private PropertyRead(bool succeeded, int nativeStatus, int propertyType, byte[] data)
            {
                Succeeded = succeeded;
                NativeStatus = nativeStatus;
                PropertyType = propertyType;
                Data = data;
            }

            public bool Succeeded { get; }

            public int NativeStatus { get; }

            public int PropertyType { get; }

            public byte[] Data { get; }

            public static PropertyRead Success(int propertyType, byte[] data)
            {
                return new PropertyRead(true, 0, propertyType, data);
            }

            public static PropertyRead Failure(int nativeStatus)
            {
                return new PropertyRead(false, nativeStatus, 0, Array.Empty<byte>());
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DevPropKey
        {
            public Guid Fmtid;
            public uint Pid;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Locate_DevNodeW(out uint device, string instanceId, uint flags);

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_Parent(out uint parent, uint device, uint flags);

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_Child(out uint child, uint device, uint flags);

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_Sibling(out uint sibling, uint device, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_ID_Size(ref int characters, uint device, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_IDW(uint device, char[] buffer, int bufferCharacters, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_DevNode_PropertyW(
            uint device,
            ref DevPropKey propertyKey,
            out int propertyType,
            byte[] buffer,
            ref int bufferBytes,
            uint flags);
    }
}
