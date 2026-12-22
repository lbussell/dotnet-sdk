// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:property RollForward=LatestMajor
#:property PublishAot=false

// Inspects a compiled MSTest assembly using System.Reflection.Metadata and prints JSON
// describing every concrete [TestClass] and its [TestMethod]s (including inherited methods
// within the same assembly, [DataRow] counts, and [DynamicData] markers).
//
// Usage:
//   dotnet run scripts/InspectTestAssembly.cs -- <path-to-test.dll>

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

if (args.Length < 1)
{
    Console.Error.WriteLine("Usage: dotnet run scripts/InspectTestAssembly.cs -- <path-to-test.dll>");
    return 1;
}

string dllPath = Path.GetFullPath(args[0]);
if (!File.Exists(dllPath))
{
    Console.Error.WriteLine($"Assembly not found: {dllPath}");
    return 1;
}

using var fs = File.OpenRead(dllPath);
using var pe = new PEReader(fs);
var reader = pe.GetMetadataReader();

var typeMap = new Dictionary<TypeDefinitionHandle, TypeDefinition>();
foreach (var th in reader.TypeDefinitions)
{
    typeMap[th] = reader.GetTypeDefinition(th);
}

string GetFullTypeName(TypeDefinitionHandle handle)
{
    var td = reader.GetTypeDefinition(handle);
    var name = reader.GetString(td.Name);
    if (td.IsNested)
    {
        return GetFullTypeName(td.GetDeclaringType()) + "+" + name;
    }
    var ns = reader.GetString(td.Namespace);
    return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
}

string? GetCustomAttributeTypeName(CustomAttribute ca)
{
    EntityHandle ctor = ca.Constructor;
    if (ctor.Kind == HandleKind.MemberReference)
    {
        var mr = reader.GetMemberReference((MemberReferenceHandle)ctor);
        if (mr.Parent.Kind == HandleKind.TypeReference)
        {
            var tr = reader.GetTypeReference((TypeReferenceHandle)mr.Parent);
            return reader.GetString(tr.Name);
        }
        if (mr.Parent.Kind == HandleKind.TypeDefinition)
        {
            var td = reader.GetTypeDefinition((TypeDefinitionHandle)mr.Parent);
            return reader.GetString(td.Name);
        }
    }
    else if (ctor.Kind == HandleKind.MethodDefinition)
    {
        var md = reader.GetMethodDefinition((MethodDefinitionHandle)ctor);
        var td = reader.GetTypeDefinition(md.GetDeclaringType());
        return reader.GetString(td.Name);
    }
    return null;
}

bool HasAttribute(CustomAttributeHandleCollection attrs, params string[] names)
{
    foreach (var cah in attrs)
    {
        var attrName = GetCustomAttributeTypeName(reader.GetCustomAttribute(cah));
        if (attrName is not null && names.Contains(attrName, StringComparer.Ordinal))
        {
            return true;
        }
    }
    return false;
}

int CountAttribute(CustomAttributeHandleCollection attrs, string name)
{
    int count = 0;
    foreach (var cah in attrs)
    {
        var attrName = GetCustomAttributeTypeName(reader.GetCustomAttribute(cah));
        if (string.Equals(attrName, name, StringComparison.Ordinal))
        {
            count++;
        }
    }
    return count;
}

List<MethodEntry> CollectMethodsForHierarchy(TypeDefinitionHandle handle)
{
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var methods = new List<MethodEntry>();

    TypeDefinitionHandle? current = handle;
    while (current is { } ch)
    {
        var td = reader.GetTypeDefinition(ch);
        foreach (var mh in td.GetMethods())
        {
            var md = reader.GetMethodDefinition(mh);
            if ((md.Attributes & MethodAttributes.Public) == 0)
            {
                continue;
            }
            bool isTest = HasAttribute(md.GetCustomAttributes(),
                "TestMethodAttribute",
                "DataTestMethodAttribute",
                "WindowsOnlyTestMethodAttribute",
                "CoreMSBuildOnlyTestMethodAttribute",
                "FullMSBuildOnlyTestMethodAttribute",
                "FactAttribute",
                "TheoryAttribute",
                "WindowsOnlyFactAttribute",
                "WindowsOnlyTheoryAttribute",
                "CoreMSBuildOnlyFactAttribute",
                "CoreMSBuildOnlyTheoryAttribute",
                "FullMSBuildOnlyFactAttribute",
                "FullMSBuildOnlyTheoryAttribute");
            if (!isTest)
            {
                continue;
            }

            var methodName = reader.GetString(md.Name);
            if (!seen.Add(methodName))
            {
                continue;
            }

            int dataRows = CountAttribute(md.GetCustomAttributes(), "DataRowAttribute");
            bool hasDynamic = HasAttribute(md.GetCustomAttributes(), "DynamicDataAttribute", "CombinatorialDataAttribute");
            bool isIgnored = HasAttribute(md.GetCustomAttributes(), "IgnoreAttribute");

            methods.Add(new MethodEntry(
                methodName,
                dataRows,
                hasDynamic,
                isIgnored,
                hasDynamic ? Math.Max(10, dataRows) : Math.Max(1, dataRows)));
        }

        if (!td.BaseType.IsNil && td.BaseType.Kind == HandleKind.TypeDefinition)
        {
            current = (TypeDefinitionHandle)td.BaseType;
        }
        else
        {
            current = null;
        }
    }

    return methods;
}

var classes = new List<ClassEntry>();
foreach (var th in reader.TypeDefinitions)
{
    var td = reader.GetTypeDefinition(th);
    if ((td.Attributes & TypeAttributes.Abstract) != 0 || (td.Attributes & TypeAttributes.Interface) != 0)
    {
        continue;
    }
    var visibility = td.Attributes & TypeAttributes.VisibilityMask;
    if (visibility != TypeAttributes.Public && visibility != TypeAttributes.NestedPublic)
    {
        continue;
    }
    if (td.GetGenericParameters().Count > 0)
    {
        continue;
    }

    bool isTestClass = HasAttribute(td.GetCustomAttributes(), "TestClassAttribute");
    var methods = CollectMethodsForHierarchy(th);
    if (!isTestClass && methods.Count == 0)
    {
        continue;
    }
    if (methods.Count == 0)
    {
        continue;
    }

    bool doNotParallelize = HasAttribute(td.GetCustomAttributes(), "DoNotParallelizeAttribute");
    classes.Add(new ClassEntry(
        GetFullTypeName(th),
        reader.GetString(td.Name),
        doNotParallelize,
        methods));
}

var orderedClasses = classes.OrderBy(c => c.fullName, StringComparer.Ordinal).ToList();
using var ms = new MemoryStream();
using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
{
    writer.WriteStartObject();
    writer.WriteString("assembly", Path.GetFileNameWithoutExtension(dllPath));
    writer.WriteString("assemblyPath", dllPath);
    writer.WriteStartArray("classes");
    foreach (var c in orderedClasses)
    {
        writer.WriteStartObject();
        writer.WriteString("fullName", c.fullName);
        writer.WriteString("shortName", c.shortName);
        writer.WriteBoolean("doNotParallelize", c.doNotParallelize);
        writer.WriteStartArray("methods");
        foreach (var m in c.methods)
        {
            writer.WriteStartObject();
            writer.WriteString("name", m.name);
            writer.WriteNumber("dataRows", m.dataRows);
            writer.WriteBoolean("hasDynamicData", m.hasDynamicData);
            writer.WriteBoolean("isIgnored", m.isIgnored);
            writer.WriteNumber("estimatedCases", m.estimatedCases);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
    writer.WriteEndArray();
    writer.WriteEndObject();
}

Console.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
return 0;

record MethodEntry(string name, int dataRows, bool hasDynamicData, bool isIgnored, int estimatedCases);
record ClassEntry(string fullName, string shortName, bool doNotParallelize, List<MethodEntry> methods);
