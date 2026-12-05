#if !NET
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
#endif
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace MFTLib.Tests;

/// <summary>
///     Verifies from raw CLI metadata that a compiled <c>MFTLib.dll</c> image carries none of the query test counters
///     or checkpoint-observer parameters, fields, properties or helper methods. Shared by the test suite and the
///     PowerShell release-package validator without loading the inspected assembly.
/// </summary>
public static class QueryInstrumentationMetadata
{
    const string ExpectedAssemblyName = "MFTLib";

    static readonly string[] ExpectedOwnerTypes =
    [
        "MFTLib.Index.BlockFile",
        "MFTLib.Index.SubtreeMembership",
        "MFTLib.Index.NamePool",
        "MFTLib.Index.NamePool+ChainWalker",
        "MFTLib.Index.NameQueryMatches",
        "MFTLib.Index.PostingCandidates",
        "MFTLib.Index.CandidateCheckpoint"
    ];

    static readonly string[] ForbiddenFieldNames = ["_nameRegionAccessCount", "_chainLinkVisitCount", "_parentReads"];
    static readonly string[] ForbiddenPropertyNames = ["NameRegionAccessCount", "ChainLinkVisitCount", "ParentReads"];

    static readonly string[] ForbiddenMethodNames =
    [
        "CountNameRegionAccess", "CountChainLinkVisit",
        "get_NameRegionAccessCount", "get_ChainLinkVisitCount", "get_ParentReads"
    ];

    static readonly string[] ObserverFieldOwners =
    [
        "MFTLib.Index.NamePool+ChainWalker",
        "MFTLib.Index.NameQueryMatches",
        "MFTLib.Index.PostingCandidates",
        "MFTLib.Index.CandidateCheckpoint"
    ];

    static readonly (string OwnerType, string MethodName, string[] ExpectedSignatures)[] ExpectedMethodGroups =
    [
        ("MFTLib.Index.NamePool", "TryFindOrdinal",
        [
            "static System.Boolean (MFTLib.Index.BlockFile, System.ReadOnlySpan`1<System.Char>, out System.UInt32&)",
            "static System.Boolean (MFTLib.Index.BlockFile, System.ReadOnlySpan`1<System.Char>, System.Threading.CancellationToken, out System.UInt32&)"
        ]),
        ("MFTLib.Index.NamePool", "WalkChain",
            ["static MFTLib.Index.NamePool+ChainWalker (MFTLib.Index.BlockFile, System.UInt64, System.Threading.CancellationToken)"]),
        ("MFTLib.Index.NamePool+ChainWalker", ".ctor",
            ["instance System.Void (MFTLib.Index.BlockFile, System.UInt64, System.Threading.CancellationToken, System.Boolean)"]),
        ("MFTLib.Index.NameQueryMatches", ".ctor",
            ["instance System.Void (MFTLib.Index.BlockFile, MFTLib.Index.SearchQuery, System.Threading.CancellationToken)"]),
        ("MFTLib.Index.PostingCandidates", "Gather",
            ["static MFTLib.Index.PostingCandidates (MFTLib.Index.BlockFile, System.ReadOnlySpan`1<System.UInt32>, System.Threading.CancellationToken)"]),
        ("MFTLib.Index.PostingCandidates", ".ctor",
            ["instance System.Void (MFTLib.Index.BlockFile, System.Threading.CancellationToken)"]),
        ("MFTLib.Index.CandidateCheckpoint", ".ctor",
            ["instance System.Void (System.Threading.CancellationToken)"])
    ];

    public static void AssertClean(byte[] imageBytes)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        using var stream = new MemoryStream(imageBytes, writable: false);
        AssertClean(stream);
    }

    public static void AssertClean(Stream imageStream)
    {
        var violations = Inspect(imageStream);
        if (violations.Count > 0)
        {
            throw new InvalidDataException(
                "MFTLib.dll contains query test instrumentation: " + string.Join("; ", violations));
        }
    }

    public static IReadOnlyList<string> Inspect(byte[] imageBytes)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        using var stream = new MemoryStream(imageBytes, writable: false);
        return Inspect(stream);
    }

    public static IReadOnlyList<string> Inspect(Stream imageStream)
    {
        ArgumentNullException.ThrowIfNull(imageStream);
        if (!imageStream.CanRead || !imageStream.CanSeek)
        {
            throw new InvalidDataException("Invalid MFTLib metadata image: stream must be readable and seekable.");
        }

        try
        {
            using var executableReader = new PEReader(imageStream, PEStreamOptions.LeaveOpen);
            if (!executableReader.HasMetadata)
            {
                throw new InvalidDataException("Invalid MFTLib metadata image: PE image contains no CLI metadata.");
            }

            var metadata = executableReader.GetMetadataReader();
            if (!metadata.IsAssembly)
            {
                throw new InvalidDataException("Invalid MFTLib metadata image: metadata does not define an assembly.");
            }

            var assemblyName = metadata.GetString(metadata.GetAssemblyDefinition().Name);
            if (!string.Equals(assemblyName, ExpectedAssemblyName, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Invalid MFTLib metadata image: expected assembly identity '{ExpectedAssemblyName}', got '{assemblyName}'.");
            }

            return CollectViolations(metadata);
        }
        catch (Exception exception) when (exception is not InvalidDataException &&
                                          exception is BadImageFormatException or InvalidOperationException or ArgumentException or IOException)
        {
            throw new InvalidDataException($"Invalid MFTLib metadata image: {exception.Message}", exception);
        }
    }

    static string[] CollectViolations(MetadataReader metadata)
    {
        var ownerDefinitions = new TypeDefinition[ExpectedOwnerTypes.Length];
        var ownerPresent = new bool[ExpectedOwnerTypes.Length];
        var violations = new GrowingStrings();

        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            var typeDefinition = metadata.GetTypeDefinition(typeHandle);
            var typeName = FormatTypeDefinition(metadata, typeHandle);
            var ownerIndex = Array.IndexOf(ExpectedOwnerTypes, typeName);
            if (ownerIndex >= 0)
            {
                ownerDefinitions[ownerIndex] = typeDefinition;
                ownerPresent[ownerIndex] = true;
            }

            CheckFields(metadata, typeDefinition, typeName, ref violations);
            CheckProperties(metadata, typeDefinition, typeName, ref violations);
            CheckMethods(metadata, typeDefinition, typeName, ref violations);
        }

        var missingOwner = Array.IndexOf(ownerPresent, false);
        if (missingOwner >= 0)
        {
            throw new InvalidDataException(
                $"Invalid MFTLib metadata image: missing expected owner type '{ExpectedOwnerTypes[missingOwner]}'.");
        }

        foreach (var (ownerType, methodName, expectedSignatures) in ExpectedMethodGroups)
        {
            var typeDefinition = ownerDefinitions[Array.IndexOf(ExpectedOwnerTypes, ownerType)];
            var actualBuffer = new GrowingStrings();
            foreach (var methodHandle in typeDefinition.GetMethods())
            {
                var method = metadata.GetMethodDefinition(methodHandle);
                if (string.Equals(metadata.GetString(method.Name), methodName, StringComparison.Ordinal))
                {
                    actualBuffer.Add(FormatMethodSignature(metadata, method));
                }
            }

            var actualSignatures = actualBuffer.ToArray();
            Array.Sort(actualSignatures, StringComparer.Ordinal);
            var expectedOrdered = (string[])expectedSignatures.Clone();
            Array.Sort(expectedOrdered, StringComparer.Ordinal);
            if (!SequencesEqual(actualSignatures, expectedOrdered))
            {
                violations.Add(
                    $"signature mismatch on {ownerType}.{methodName}: expected [{string.Join(" | ", expectedOrdered)}], got [{string.Join(" | ", actualSignatures)}]");
            }
        }

        return violations.ToArray();
    }

    static void CheckFields(MetadataReader metadata, TypeDefinition typeDefinition, string typeName,
        ref GrowingStrings violations)
    {
        var checkObserverField = Array.IndexOf(ObserverFieldOwners, typeName) >= 0;
        foreach (var fieldHandle in typeDefinition.GetFields())
        {
            var field = metadata.GetFieldDefinition(fieldHandle);
            var fieldName = metadata.GetString(field.Name);
            if (Array.IndexOf(ForbiddenFieldNames, fieldName) >= 0)
            {
                violations.Add($"forbidden FieldDef {typeName}.{fieldName}");
            }

            if (checkObserverField && string.Equals(DecodeFieldType(metadata, field), "System.Action", StringComparison.Ordinal))
            {
                violations.Add($"forbidden System.Action observer field {typeName}.{fieldName}");
            }
        }
    }

    static void CheckProperties(MetadataReader metadata, TypeDefinition typeDefinition, string typeName,
        ref GrowingStrings violations)
    {
        foreach (var propertyHandle in typeDefinition.GetProperties())
        {
            var propertyName = metadata.GetString(metadata.GetPropertyDefinition(propertyHandle).Name);
            if (Array.IndexOf(ForbiddenPropertyNames, propertyName) >= 0)
            {
                violations.Add($"forbidden PropertyDef {typeName}.{propertyName}");
            }
        }
    }

    static void CheckMethods(MetadataReader metadata, TypeDefinition typeDefinition, string typeName,
        ref GrowingStrings violations)
    {
        foreach (var methodHandle in typeDefinition.GetMethods())
        {
            var methodName = metadata.GetString(metadata.GetMethodDefinition(methodHandle).Name);
            if (Array.IndexOf(ForbiddenMethodNames, methodName) >= 0)
            {
                violations.Add($"forbidden MethodDef {typeName}.{methodName}");
            }
        }
    }

    static bool SequencesEqual(string[] left, string[] right)
    {
        var count = left.Length;
        if (count != right.Length)
        {
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            if (!string.Equals(left[index], right[index], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    static string DecodeFieldType(MetadataReader metadata, FieldDefinition field)
    {
        var blob = metadata.GetBlobReader(field.Signature);
        if (blob.ReadSignatureHeader().Kind != SignatureKind.Field)
        {
            throw new BadImageFormatException("Expected a field signature.");
        }

        return DecodeType(metadata, ref blob);
    }

    static string FormatMethodSignature(MetadataReader metadata, MethodDefinition method)
    {
        var blob = metadata.GetBlobReader(method.Signature);
        var header = blob.ReadSignatureHeader();
        if (header.Kind != SignatureKind.Method)
        {
            throw new BadImageFormatException("Expected a method signature.");
        }

        var genericParameterCount = header.IsGeneric ? blob.ReadCompressedInteger() : 0;
        var parameterCount = blob.ReadCompressedInteger();
        var returnType = DecodeType(metadata, ref blob);
        var parameters = new string[parameterCount];
        for (var index = 0; index < parameterCount; index++)
        {
            parameters[index] = DecodeType(metadata, ref blob);
        }

        foreach (var handle in method.GetParameters())
        {
            var parameter = metadata.GetParameter(handle);
            if (parameter.SequenceNumber > parameterCount)
            {
                throw new BadImageFormatException("Parameter sequence exceeds the signature parameter count.");
            }
            if (parameter.SequenceNumber > 0 && (parameter.Attributes & ParameterAttributes.Out) != 0)
            {
                parameters[parameter.SequenceNumber - 1] = "out " + parameters[parameter.SequenceNumber - 1];
            }
        }

        var kind = (method.Attributes & MethodAttributes.Static) != 0 ? "static" : "instance";
        var convention = header.CallingConvention == SignatureCallingConvention.Default ? "" : " " + header.CallingConvention;
        var genericSuffix = genericParameterCount > 0 ? $"`{genericParameterCount}" : string.Empty;
        return $"{kind}{convention} {returnType} {genericSuffix}({string.Join(", ", parameters)})";
    }

    static string DecodeType(MetadataReader metadata, ref BlobReader blob)
    {
        var code = blob.ReadSignatureTypeCode();
        switch (code)
        {
            case SignatureTypeCode.Boolean or SignatureTypeCode.Char or SignatureTypeCode.SByte or SignatureTypeCode.Byte
                or SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 or SignatureTypeCode.Int32 or SignatureTypeCode.UInt32
                or SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 or SignatureTypeCode.Single or SignatureTypeCode.Double
                or SignatureTypeCode.IntPtr or SignatureTypeCode.UIntPtr or SignatureTypeCode.Object or SignatureTypeCode.String
                or SignatureTypeCode.Void or SignatureTypeCode.TypedReference:
                return "System." + code;
            case SignatureTypeCode.TypeHandle:
                return FormatTypeHandle(metadata, blob.ReadTypeHandle());
            case SignatureTypeCode.ByReference:
                return DecodeType(metadata, ref blob) + "&";
            case SignatureTypeCode.Pointer:
                return DecodeType(metadata, ref blob) + "*";
            case SignatureTypeCode.Pinned:
                return DecodeType(metadata, ref blob);
            case SignatureTypeCode.SZArray:
                return DecodeType(metadata, ref blob) + "[]";
            case SignatureTypeCode.Array:
                return DecodeArrayType(metadata, ref blob);
            case SignatureTypeCode.GenericTypeInstance:
                _ = blob.ReadCompressedInteger();
                var genericType = FormatTypeHandle(metadata, blob.ReadTypeHandle());
                var argumentCount = blob.ReadCompressedInteger();
                var arguments = new string[argumentCount];
                for (var index = 0; index < argumentCount; index++)
                {
                    arguments[index] = DecodeType(metadata, ref blob);
                }

                return $"{genericType}<{string.Join(", ", arguments)}>";
            case SignatureTypeCode.GenericTypeParameter:
                return "!" + blob.ReadCompressedInteger();
            case SignatureTypeCode.GenericMethodParameter:
                return "!!" + blob.ReadCompressedInteger();
            case SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier:
                _ = blob.ReadTypeHandle();
                return DecodeType(metadata, ref blob);
            case SignatureTypeCode.FunctionPointer:
                SkipMethodSignature(metadata, ref blob);
                return "fnptr";
            default:
                throw new BadImageFormatException($"Unsupported signature type code: {code}.");
        }
    }

    static string DecodeArrayType(MetadataReader metadata, ref BlobReader blob)
    {
        var elementType = DecodeType(metadata, ref blob);
        var rank = blob.ReadCompressedInteger();
        for (var count = blob.ReadCompressedInteger(); count > 0; count--)
        {
            _ = blob.ReadCompressedInteger();
        }

        for (var count = blob.ReadCompressedInteger(); count > 0; count--)
        {
            _ = blob.ReadCompressedSignedInteger();
        }

        return elementType + "[" + new string(',', Math.Max(rank - 1, 0)) + "]";
    }

    static void SkipMethodSignature(MetadataReader metadata, ref BlobReader blob)
    {
        if (blob.ReadSignatureHeader().IsGeneric)
        {
            _ = blob.ReadCompressedInteger();
        }

        var parameterCount = blob.ReadCompressedInteger();
        _ = DecodeType(metadata, ref blob);
        for (; parameterCount > 0; parameterCount--)
        {
            _ = DecodeType(metadata, ref blob);
        }
    }

    static string FormatTypeHandle(MetadataReader metadata, EntityHandle handle) =>
        handle.Kind switch
        {
            HandleKind.TypeDefinition => FormatTypeDefinition(metadata, (TypeDefinitionHandle)handle),
            HandleKind.TypeReference => FormatTypeReference(metadata, (TypeReferenceHandle)handle),
            HandleKind.TypeSpecification => FormatTypeSpecification(metadata, (TypeSpecificationHandle)handle),
            _ => throw new BadImageFormatException($"Unexpected type handle kind: {handle.Kind}.")
        };

    static string FormatTypeDefinition(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var definition = metadata.GetTypeDefinition(handle);
        var name = metadata.GetString(definition.Name);
        var declaring = definition.GetDeclaringType();
        return declaring.IsNil
            ? QualifyNamespace(metadata.GetString(definition.Namespace), name)
            : FormatTypeDefinition(metadata, declaring) + "+" + name;
    }

    static string FormatTypeReference(MetadataReader metadata, TypeReferenceHandle handle)
    {
        var reference = metadata.GetTypeReference(handle);
        var name = metadata.GetString(reference.Name);
        return reference.ResolutionScope.Kind == HandleKind.TypeReference
            ? FormatTypeReference(metadata, (TypeReferenceHandle)reference.ResolutionScope) + "+" + name
            : QualifyNamespace(metadata.GetString(reference.Namespace), name);
    }

    static string FormatTypeSpecification(MetadataReader metadata, TypeSpecificationHandle handle)
    {
        var blob = metadata.GetBlobReader(metadata.GetTypeSpecification(handle).Signature);
        return DecodeType(metadata, ref blob);
    }

    static string QualifyNamespace(string namespaceName, string typeName) =>
        namespaceName.Length == 0 ? typeName : namespaceName + "." + typeName;

    struct GrowingStrings
    {
        string[]? _items;
        int _count;

        public void Add(string item)
        {
            _items ??= new string[4];
            if (_count == _items.Length)
            {
                Array.Resize(ref _items, _items.Length * 2);
            }

            _items[_count++] = item;
        }

        public readonly string[] ToArray() => _items is null ? [] : _items[.._count];
    }
}
