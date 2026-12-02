using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Moq;
using NUnit.Framework;
using SnVerify.Domain.Product;
using SnVerify.Infrastructure.Yme009;
using SnVerify.Services.Logging;
using SnVerify.Services.Yme009;

namespace SnVerify.Tests.Domain
{
    [TestFixture]
    public class Yme009AdbInterfaceInspectionTests
    {
        private const string Cdc = @"USB\VID_1111&PID_2222&MI_02\CDC";
        private const string Parent = @"USB\VID_1111&PID_2222\BOARD";
        private const string AdbInterface = @"USB\VID_1111&PID_2222&MI_03\ADB";
        private const string AdbCompatible = @"USB\Class_FF&SubClass_42&Prot_01";

        [Test]
        public void Should_ReturnPresent_When_CompositeChildHasBoundedAdbCompatibleId()
        {
            var reader = Board(Parent, new[] { AdbInterface }, new[] { AdbCompatible });

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.Presence, Is.EqualTo(Yme009AdbInterfacePresence.ConfirmedPresent));
            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.None));
            Assert.That(result.CompositeParentInstanceId, Is.EqualTo(Parent));
        }

        [Test]
        public void Should_ReturnAbsent_When_CompositeChildrenHaveNoAdbInterface()
        {
            var reader = Board(Parent, new[] { AdbInterface }, new[] { @"USB\Class_02&SubClass_02&Prot_01" });

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.Presence, Is.EqualTo(Yme009AdbInterfacePresence.ConfirmedAbsent));
            Assert.That(result.CompositeParentInstanceId, Is.EqualTo(Parent));
        }

        [Test]
        public void Should_ReturnUnknown_When_StartNodeCannotBeLocated()
        {
            var reader = new GraphReader { LocateStatus = 0x0D };

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.Presence, Is.EqualTo(Yme009AdbInterfacePresence.Unknown));
            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.StartNodeNotFound));
            Assert.That(result.NativeStatus, Is.EqualTo(0x0D));
        }

        [Test]
        public void Should_ReturnUnknown_When_ParentChainFails()
        {
            var reader = new GraphReader { ParentStatus = 5 };
            reader.LocateIds.Add(Cdc);

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.ParentChainFailed));
            Assert.That(result.NativeStatus, Is.EqualTo(5));
        }

        [Test]
        public void Should_ReturnUnknown_When_ParentChainCycles()
        {
            var reader = new GraphReader();
            reader.LocateIds.Add(Cdc);
            reader.ParentOf[Cdc] = "NODE-B";
            reader.ParentOf["NODE-B"] = Cdc;

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.ParentChainFailed));
            Assert.That(result.NativeStatus, Is.EqualTo(0));
        }

        [Test]
        public void Should_ReturnUnknown_When_ParentChainExceedsSixteenHops()
        {
            var reader = new GraphReader();
            reader.LocateIds.Add("N0");
            for (var i = 0; i < 16; i++)
                reader.ParentOf["N" + i] = "N" + (i + 1);

            var result = Yme009AdbInterfaceInspector.Inspect("N0", reader, CancellationToken.None);

            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.ParentWalkLimitReached));
        }

        [Test]
        public void Should_AcceptCompositeParent_When_ItIsTheSixteenthHop()
        {
            var reader = new GraphReader();
            reader.LocateIds.Add("N0");
            for (var i = 0; i < 15; i++)
                reader.ParentOf["N" + i] = "N" + (i + 1);
            reader.ParentOf["N15"] = Parent;
            reader.Services[Parent] = "usbccgp";
            reader.ChildrenOf[Parent] = Array.Empty<string>();

            var result = Yme009AdbInterfaceInspector.Inspect("N0", reader, CancellationToken.None);

            Assert.That(result.Presence, Is.EqualTo(Yme009AdbInterfacePresence.ConfirmedAbsent));
            Assert.That(result.CompositeParentInstanceId, Is.EqualTo(Parent));
        }

        [Test]
        public void Should_ReturnUnknown_When_ChildEnumerationFails()
        {
            var reader = Board(Parent, Array.Empty<string>(), Array.Empty<string>());
            reader.ChildrenStatus = 7;

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.ChildEnumerationFailed));
            Assert.That(result.NativeStatus, Is.EqualTo(7));
        }

        [Test]
        public void Should_ReturnUnknown_When_ChildListContainsDuplicate()
        {
            var reader = Board(Parent, new[] { AdbInterface, AdbInterface }, new[] { AdbCompatible });

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.ChildEnumerationFailed));
            Assert.That(result.NativeStatus, Is.EqualTo(Yme009AdbInterfaceInspector.LocalGuardStatus));
        }

        [Test]
        public void Should_ReturnUnknown_When_ChildListExceedsSixtyFour()
        {
            var children = new string[65];
            for (var i = 0; i < children.Length; i++)
                children[i] = "CHILD-" + i;
            var reader = Board(Parent, children, new[] { @"USB\Class_02&SubClass_02&Prot_01" });

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.ChildEnumerationFailed));
        }

        [Test]
        public void Should_ReturnUnknown_When_CompatibleIdsCannotBeRead()
        {
            var reader = Board(Parent, new[] { AdbInterface }, new[] { AdbCompatible });
            reader.CompatibleStatus = 9;

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.CompatibleIdsUnreadable));
            Assert.That(result.NativeStatus, Is.EqualTo(9));
        }

        [Test]
        public void Should_MatchOnlyBoundedCompatibleFields_When_IdContainsSimilarText()
        {
            Assert.That(Yme009AdbInterfaceInspector.MatchesCompatibleId(AdbCompatible), Is.True);
            Assert.That(Yme009AdbInterfaceInspector.MatchesCompatibleId(@"USB\class_ff&subclass_42&prot_01"), Is.True);
            Assert.That(Yme009AdbInterfaceInspector.MatchesCompatibleId(@"USB\Class_FF0&SubClass_42&Prot_01"), Is.False);
            Assert.That(Yme009AdbInterfaceInspector.MatchesCompatibleId(@"USB\Class_FF&SubClass_420&Prot_01"), Is.False);
            Assert.That(Yme009AdbInterfaceInspector.MatchesCompatibleId(@"USB\Class_FF&SubClass_42&Prot_010"), Is.False);
            Assert.That(Yme009AdbInterfaceInspector.MatchesCompatibleId("Class_FFSubClass_42Prot_01"), Is.False);
            Assert.That(Yme009AdbInterfaceInspector.MatchesCompatibleId(@"USB\Class_FF&SubClass_42"), Is.False);
        }

        [Test]
        public void Should_TreatWrongPropertyTypeAsUnreadable_When_CompatibleIdsAreDecoded()
        {
            var wrongType = CfgmgrYme009UsbRelationReader.InterpretCompatibleIds(1, new byte[2]);
            var oddLength = CfgmgrYme009UsbRelationReader.InterpretCompatibleIds(0x12, new byte[] { 1 });
            var text = Encoding.Unicode.GetBytes(AdbCompatible + "\0");
            var single = CfgmgrYme009UsbRelationReader.InterpretCompatibleIds(0x12, text);
            var listBytes = Encoding.Unicode.GetBytes(AdbCompatible + "\0" + @"USB\Class_02&SubClass_02&Prot_01" + "\0\0");
            var list = CfgmgrYme009UsbRelationReader.InterpretCompatibleIds(0x2012, listBytes);

            Assert.That(wrongType.Succeeded, Is.False);
            Assert.That(wrongType.NativeStatus, Is.EqualTo(Yme009AdbInterfaceInspector.LocalGuardStatus));
            Assert.That(oddLength.Succeeded, Is.False);
            Assert.That(single.Succeeded, Is.True);
            Assert.That(single.Value, Is.EqualTo(new[] { AdbCompatible }));
            Assert.That(list.Succeeded, Is.True);
            Assert.That(list.Value, Is.EqualTo(new[] { AdbCompatible, @"USB\Class_02&SubClass_02&Prot_01" }));
        }

        [Test]
        public void Should_RejectTheSixtyFifthChild_When_SiblingWalkExceedsLimit()
        {
            var count = 0;
            var overflow = CfgmgrYme009UsbRelationReader.CollectChildren(() =>
            {
                count++;
                return Yme009UsbRelationRead<string>.Success("C" + count);
            });
            count = 0;
            var exact = CfgmgrYme009UsbRelationReader.CollectChildren(() =>
            {
                count++;
                return count <= 64
                    ? Yme009UsbRelationRead<string>.Success("C" + count)
                    : Yme009UsbRelationRead<string>.Success(default!);
            });
            var duplicate = CfgmgrYme009UsbRelationReader.CollectChildren(() =>
                Yme009UsbRelationRead<string>.Success(count++ == 0 ? "A" : "A"));

            Assert.That(overflow.Succeeded, Is.False);
            Assert.That(overflow.NativeStatus, Is.EqualTo(Yme009AdbInterfaceInspector.LocalGuardStatus));
            Assert.That(exact.Succeeded, Is.True);
            Assert.That(exact.Value, Has.Count.EqualTo(64));
            Assert.That(duplicate.Succeeded, Is.False);
        }

        [Test]
        public void Should_PropagateCancellation_When_InspectionIsCancelled()
        {
            var reader = Board(Parent, new[] { AdbInterface }, new[] { AdbCompatible });

            Assert.Throws<OperationCanceledException>(() =>
                Yme009AdbInterfaceInspector.Inspect(Cdc, reader, new CancellationToken(true)));
        }

        [Test]
        public void Should_PropagateCancellation_When_RelationReaderCancels()
        {
            var reader = new GraphReader { ThrowOnLocate = true };

            Assert.Throws<OperationCanceledException>(() =>
                Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None));
        }

        [Test]
        public void Should_ReturnUnexpectedUnknown_When_CheckThrowsNonCancellation()
        {
            var check = new Yme009AdbInterfaceCheck(
                () => throw new InvalidOperationException("cfgmgr"),
                Mock.Of<ILoggingService>());

            var result = check.Inspect(Cdc, CancellationToken.None);

            Assert.That(result.Presence, Is.EqualTo(Yme009AdbInterfacePresence.Unknown));
            Assert.That(result.UnknownReason, Is.EqualTo(Yme009AdbInterfaceUnknownReason.Unexpected));
        }

        [Test]
        public void Should_PropagateCancellation_When_CheckIsCancelled()
        {
            var created = false;
            var check = new Yme009AdbInterfaceCheck(
                () =>
                {
                    created = true;
                    return new GraphReader();
                },
                Mock.Of<ILoggingService>());

            Assert.Throws<OperationCanceledException>(() => check.Inspect(Cdc, new CancellationToken(true)));
            Assert.Throws<OperationCanceledException>(() =>
                new Yme009AdbInterfaceCheck(() => throw new OperationCanceledException(), Mock.Of<ILoggingService>())
                    .Inspect(Cdc, CancellationToken.None));
            Assert.That(created, Is.False);
        }

        [Test]
        public void Should_LocateCompositeParentByShape_When_ServiceCannotBeRead()
        {
            var reader = Board(Parent, Array.Empty<string>(), Array.Empty<string>());
            reader.ServiceStatus = 4;

            var result = Yme009AdbInterfaceInspector.Inspect(Cdc, reader, CancellationToken.None);

            Assert.That(result.Presence, Is.EqualTo(Yme009AdbInterfacePresence.ConfirmedAbsent));
            Assert.That(Yme009AdbInterfaceInspector.IsCompositeParentLocation(@"USB\VID_1111&PID_2222&MI_03\ADB", null), Is.False);
            Assert.That(Yme009AdbInterfaceInspector.IsCompositeParentLocation(Parent, "USBCCGP"), Is.True);
        }

        private static GraphReader Board(string parent, string[] children, string[] compatibleIds)
        {
            var reader = new GraphReader();
            reader.LocateIds.Add(Cdc);
            reader.ParentOf[Cdc] = parent;
            reader.Services[parent] = "usbccgp";
            reader.ChildrenOf[parent] = children;
            for (var i = 0; i < children.Length; i++)
                reader.CompatibleOf[children[i]] = compatibleIds;
            return reader;
        }

        private sealed class GraphReader : IYme009UsbRelationReader
        {
            public int LocateStatus { get; set; }

            public int ParentStatus { get; set; }

            public int ChildrenStatus { get; set; }

            public int CompatibleStatus { get; set; }

            public int ServiceStatus { get; set; }

            public bool ThrowOnLocate { get; set; }

            public HashSet<string> LocateIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string> ParentOf { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string> Services { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string[]> ChildrenOf { get; } = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string[]> CompatibleOf { get; } = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

            public Yme009UsbRelationRead<string> Locate(string instanceId)
            {
                if (ThrowOnLocate)
                    throw new OperationCanceledException();
                if (LocateStatus != 0)
                    return Yme009UsbRelationRead<string>.Failure(LocateStatus);
                return Yme009UsbRelationRead<string>.Success(instanceId);
            }

            public Yme009UsbRelationRead<string> Parent(string instanceId)
            {
                if (ParentStatus != 0)
                    return Yme009UsbRelationRead<string>.Failure(ParentStatus);
                if (ParentOf.TryGetValue(instanceId, out var parent))
                    return Yme009UsbRelationRead<string>.Success(parent);
                return Yme009UsbRelationRead<string>.Success(default!);
            }

            public Yme009UsbRelationRead<IReadOnlyList<string>> Children(string instanceId)
            {
                if (ChildrenStatus != 0)
                    return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(ChildrenStatus);
                if (ChildrenOf.TryGetValue(instanceId, out var children))
                    return Yme009UsbRelationRead<IReadOnlyList<string>>.Success(children);
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Success(Array.Empty<string>());
            }

            public Yme009UsbRelationRead<string> Service(string instanceId)
            {
                if (ServiceStatus != 0)
                    return Yme009UsbRelationRead<string>.Failure(ServiceStatus);
                if (Services.TryGetValue(instanceId, out var service))
                    return Yme009UsbRelationRead<string>.Success(service);
                return Yme009UsbRelationRead<string>.Success(string.Empty);
            }

            public Yme009UsbRelationRead<IReadOnlyList<string>> CompatibleIds(string instanceId)
            {
                if (CompatibleStatus != 0)
                    return Yme009UsbRelationRead<IReadOnlyList<string>>.Failure(CompatibleStatus);
                if (CompatibleOf.TryGetValue(instanceId, out var ids))
                    return Yme009UsbRelationRead<IReadOnlyList<string>>.Success(ids);
                return Yme009UsbRelationRead<IReadOnlyList<string>>.Success(Array.Empty<string>());
            }
        }
    }
}
