// Public types whose constructors may or may not initialize their automatic properties, so PublicMemberCallerTests
// can prove the reader credits a property through a constructor only when that constructor's own IL stores one of
// its arguments straight into the property's backing field. The reader is pointed at the test assembly by file path
// with this namespace as its surface. Nothing in production references it and nothing should.
using System.Text;

namespace MFTLib.Tests.CallerGateFixtures;

// A parameter with the property's exact name and type that is never stored.
public record CallerGateIgnoredRecord
{
#pragma warning disable IDE1006 // parameter intentionally shares the property's spelling while the constructor does not directly store it in that property's backing field
    public CallerGateIgnoredRecord(int Value)
#pragma warning restore IDE1006
    {
        Echo = Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public int Value { get; init; }

    public string Echo { get; }
}

// The only constructor with a Value parameter delegates and never stores it.
public record CallerGateOverloadRecord(int Seed)
{
#pragma warning disable IDE1006 // parameter intentionally shares the property's spelling while the constructor does not directly store it in that property's backing field
    public CallerGateOverloadRecord(int Value, bool flag) : this(Value + (flag ? 1 : 0))
#pragma warning restore IDE1006
    {
    }

    public int Value { get; init; }
}

// The positional and the replaced property are stored from arguments; the constant one is not.
public record CallerGateInitializedRecord(int First, int Second)
{
    // ReSharper disable once RedundantExplicitPositionalPropertyDeclaration
    // aislop-ignore-next-line jb/RedundantExplicitPositionalPropertyDeclaration -- explicitly authored positional property is required to test constructor-store attribution
    public int First { get; init; } = First;

    public int Constant { get; init; } = 42;

    public int Total => First + Second + Constant;
}

// An argument is stored straight into a field, but not the field the property reads.
public record CallerGateOtherFieldRecord
{
    readonly int _other;

#pragma warning disable IDE1006 // parameter intentionally shares the property's spelling while the constructor does not directly store it in that property's backing field
    public CallerGateOtherFieldRecord(int Value)
#pragma warning restore IDE1006
    {
        _other = Value;
    }

    public int Value { get; init; }

#pragma warning disable RCS1085 // The field behind Other is stored from the constructor argument, which is the case under test
    // ReSharper disable once ConvertToAutoProperty
    // aislop-ignore-next-line jb/ConvertToAutoProperty dotnet/RCS1085 -- the explicit field is the case: the argument is stored into a field behind Other, not into Value's backing field
    public int Other => _other;
#pragma warning restore RCS1085
}

// The constructor with the matching parameter is not public.
public record CallerGateInternalConstructorRecord
{
    internal CallerGateInternalConstructorRecord(int value)
    {
        Stored = value;
    }

    public int Stored { get; }
}

// The constructor assigns through the init accessor, which stores nothing itself.
public record CallerGateSetterRecord
{
    // ReSharper disable once ConvertToPrimaryConstructor
    // aislop-ignore-next-line jb/ConvertToPrimaryConstructor -- the constructor assigns through the init accessor, which stores nothing itself; a primary constructor would change the case under test
    public CallerGateSetterRecord(int value)
    {
        Value = value;
    }

    public int Value { get; init; }
}

public record CallerGateGenericRecord<T>(T Item);

public record CallerGateGenericIgnoredRecord<T>
{
#pragma warning disable IDE1006 // parameter intentionally shares the property's spelling while the constructor does not directly store it in that property's backing field
    // ReSharper disable once ConvertToPrimaryConstructor
    // aislop-ignore-next-line jb/ConvertToPrimaryConstructor -- the never-stored Value parameter on a generic record is the uncredited case; a primary constructor would store it
    public CallerGateGenericIgnoredRecord(T Value)
#pragma warning restore IDE1006
    {
        Echo = Value;
    }

    public T? Value { get; init; }

    public T Echo { get; }
}

public readonly record struct CallerGateStructRecord(int Amount);

public record struct CallerGateStructIgnoredRecord
{
#pragma warning disable IDE1006 // parameter intentionally shares the property's spelling while the constructor does not directly store it in that property's backing field
    // ReSharper disable once ConvertToPrimaryConstructor
    // aislop-ignore-next-line jb/ConvertToPrimaryConstructor -- the never-stored Value parameter on a record struct is the uncredited case; a primary constructor would store it
    public CallerGateStructIgnoredRecord(int Value)
#pragma warning restore IDE1006
        : this()
    {
        Echo = Value;
    }

    public int Value { get; init; }

    public int Echo { get; }
}

// Constructors that name the argument and the field but do not run straight through to the store.
public record CallerGateStraightRecord
{
    // ReSharper disable once ConvertToPrimaryConstructor
    // aislop-ignore-next-line jb/ConvertToPrimaryConstructor -- the argument stored straight into the property is the credited case, and the explicit constructor body is what the gate reads
    public CallerGateStraightRecord(int value)
    {
        Value = value;
    }

    public int Value { get; }
}

// Delegates with this(...) and also stores an argument itself.
public record CallerGateDelegatingStoreRecord(int Seed)
{
    public CallerGateDelegatingStoreRecord(int value, string label) : this(label.Length)
    {
        Value = value;
    }

    public int Value { get; }
}

public record CallerGateMutatedRecord
{
    public CallerGateMutatedRecord(int value)
    {
        value++;
        Value = value;
    }

    public int Value { get; }
}

public record CallerGateOverwrittenRecord
{
    public CallerGateOverwrittenRecord(int value)
    {
        Value = value;
        Value = 0;
    }

    public int Value { get; }
}

public record CallerGateConditionalRecord
{
    public CallerGateConditionalRecord(int value, bool store)
    {
        if (store)
        {
            Value = value;
        }
    }

    public int Value { get; }
}

public record CallerGateGuardedRecord
{
    public CallerGateGuardedRecord(int value)
    {
        if (value < 0)
        {
            throw new InvalidOperationException("negative");
        }

        Value = value;
    }

    public int Value { get; }
}

// Not a record: a private PrintMembers must not make it one.
public class CallerGatePlainClass
{
    // ReSharper disable once ConvertToPrimaryConstructor
    // aislop-ignore-next-line jb/ConvertToPrimaryConstructor -- a plain class is not a record, so its constructor must stay an explicit body that stores the argument
    public CallerGatePlainClass(int value)
    {
        Stored = value;
    }

    public int Stored { get; }

    public static bool operator ==(CallerGatePlainClass? left, CallerGatePlainClass? right) =>
        left?.Stored == right?.Stored;

    public static bool operator !=(CallerGatePlainClass? left, CallerGatePlainClass? right) => !(left == right);

    public override bool Equals(object? obj) => obj is CallerGatePlainClass other && other.Stored == Stored;

    public override int GetHashCode() => Stored;

    public string Describe() => PrintMembers().ToString(System.Globalization.CultureInfo.InvariantCulture);

    int PrintMembers() => Stored;
}

// Authored versions of every member a record could have synthesized; the type is still a record.
public record CallerGateAuthoredEverythingRecord(int Id)
{
    public virtual bool Equals(CallerGateAuthoredEverythingRecord? other) => other is not null && Id == other.Id;

    public override int GetHashCode() => Id;

    public override string ToString() => "authored";

    protected virtual bool PrintMembers(StringBuilder builder)
    {
        builder.Append(Id);
        return true;
    }
}

public readonly record struct CallerGateAuthoredEverythingStruct(int Id)
{
    public bool Equals(CallerGateAuthoredEverythingStruct other) => Id == other.Id;

    public override int GetHashCode() => Id;

    public override string ToString()
    {
        var builder = new StringBuilder();
        PrintMembers(builder);
        return builder.ToString();
    }

    bool PrintMembers(StringBuilder builder)
    {
        builder.Append(Id);
        return true;
    }
}

// Reads every property the fixtures declare only to be constructed, so no unused-accessor warning hides in them.
static class CallerGateFixtureConstructorReads
{
    internal static object Read(CallerGateIgnoredRecord ignored, CallerGateOverloadRecord overload,
        CallerGateInternalConstructorRecord internalConstructor, CallerGateSetterRecord setter,
        CallerGateGenericRecord<int> generic, CallerGateGenericIgnoredRecord<int> genericIgnored,
        CallerGateStructRecord structure, CallerGateStructIgnoredRecord structureIgnored,
        CallerGateOtherFieldRecord otherField, CallerGateStraightRecord straight, CallerGateMutatedRecord mutated,
        CallerGateOverwrittenRecord overwritten, CallerGateConditionalRecord conditional,
        CallerGateGuardedRecord guarded, CallerGateDelegatingStoreRecord delegating) =>
        (ignored.Echo, overload.Seed, internalConstructor.Stored, setter.Value, generic.Item, genericIgnored.Echo,
            structure.Amount, structureIgnored.Echo, otherField.Value, straight.Value, mutated.Value, overwritten.Value,
            conditional.Value, guarded.Value, delegating.Value, delegating.Seed);

    internal static CallerGateOtherFieldRecord Initialize() => new(1) { Value = 2 };
}
