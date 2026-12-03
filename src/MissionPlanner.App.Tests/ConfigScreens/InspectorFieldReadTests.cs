using System.Reflection;
using System.Runtime.InteropServices;
using MissionPlanner.App.Core.ViewModels.ConfigScreens;

namespace MissionPlanner.App.Tests.ConfigScreens;

/// <summary>
/// The inspector reads every field of every message. On Apple Silicon a reflection read of a misaligned
/// field (an extension field after smaller ones in the packed structs) killed the app with SIGBUS.
/// </summary>
[TestClass]
public class InspectorFieldReadTests
{
    private static IEnumerable<Type> MessageTypes() =>
        MAVLink.MAVLINK_MESSAGE_INFOS.Select(m => m.type).Where(t => t != null).Distinct();

    [TestMethod]
    public void SomeMessagesHaveMisalignedFields()
    {
        // what made the reflection read crash: without such fields the test below would prove nothing
        var misaligned = MessageTypes()
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Instance)
                .Where(f => f.FieldType.IsPrimitive && Marshal.SizeOf(f.FieldType) > 1
                            && Marshal.OffsetOf(t, f.Name).ToInt64() % Marshal.SizeOf(f.FieldType) != 0)
                .Select(f => t.Name + "." + f.Name))
            .ToList();
        Assert.IsNotEmpty(misaligned);
    }

    [TestMethod]
    public void EveryFieldOfEveryMessageReadsSafelyAndAsReflectionWould()
    {
        var count = 0;
        foreach (var type in MessageTypes())
        {
            // every byte different, so a wrong offset would show (and no reflection writes: they fault too)
            var size = Marshal.SizeOf(type);
            var bytes = Enumerable.Range(0, size).Select(i => (byte)(i * 37 + 11)).ToArray();
            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            object data;
            try
            {
                data = Marshal.PtrToStructure(handle.AddrOfPinnedObject(), type)!;
            }
            finally
            {
                handle.Free();
            }

            foreach (var field in InspectorFormat.FieldsOf(type))
            {
                var value = field.GetValue(data);
                InspectorFormat.FormatField(field, data);
                // reflection itself is the crash on Apple Silicon; elsewhere it is the reference
                if (!(OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64))
                {
                    var expected = field.Info.GetValue(data);
                    if (expected is Array a)
                        CollectionAssert.AreEqual(a, (Array)value!, $"{type.Name}.{field.Name}");
                    else
                        Assert.AreEqual(expected, value, $"{type.Name}.{field.Name}");
                }

                count++;
            }
        }

        Assert.IsGreaterThan(1000, count);
    }
}
