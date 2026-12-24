using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace HotChocolate.Data.Athena.Tests;

// DX-02: everything the library throws as an error of GraphQL is an AthenaException. A plain GraphQLException is what a caller outside a resolver
// cannot tell from an exception of Hot Chocolate itself, so a new place that makes one has to fail here and not in a review.
public class AthenaExceptionGuardTests
{
    private static readonly Dictionary<short, OpCode> s_opCodes = typeof(OpCodes)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(code => code.Value);

    [Fact]
    public void No_source_file_names_a_new_GraphQLException()
    {
        var found = new List<string>();

        foreach (var file in SourceFiles())
        {
            var lines = File.ReadAllLines(file);

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimStart();

                if (!line.StartsWith("//", StringComparison.Ordinal) && lines[i].Contains("new GraphQLException(", StringComparison.Ordinal))
                {
                    found.Add($"{System.IO.Path.GetRelativePath(Root(), file)}:{i + 1}");
                }
            }
        }

        Assert.True(found.Count == 0, $"AthenaException.Create(...) makes the exception of an error; these places make a plain GraphQLException: {string.Join(", ", found)}");
    }

    [Fact]
    public void No_assembly_of_the_library_constructs_a_plain_GraphQLException()
    {
        var assemblies = Directory.EnumerateFiles(AppContext.BaseDirectory, "HotChocolate.Data.Athena*.dll")
            .Where(file => !System.IO.Path.GetFileName(file).Contains(".Tests.", StringComparison.Ordinal))
            .ToList();

        Assert.Contains(assemblies, file => System.IO.Path.GetFileName(file) == "HotChocolate.Data.Athena.dll");

        var found = assemblies.SelectMany(PlainConstructions).Distinct().Order(StringComparer.Ordinal).ToList();

        Assert.True(found.Count == 0, $"Methods that construct a plain GraphQLException (use AthenaException.Create): {string.Join(", ", found)}");
    }

    [Fact]
    public void The_scan_of_the_assemblies_sees_a_construction_when_there_is_one()
    {
        // The probe is in this assembly, so the scan is shown to find what it looks for.
        var found = PlainConstructions(typeof(AthenaExceptionGuardTests).Assembly.Location);

        Assert.Contains(found, name => name.Contains(nameof(Probe), StringComparison.Ordinal));
    }

    // A method that does what the scan looks for.
    private static Exception Probe() => new GraphQLException("probe");

    // The methods of an assembly that run `newobj GraphQLException::.ctor`: the tokens of the constructors are read from the metadata and the
    // instructions are decoded one by one, so that an operand is never taken for an instruction.
    private static List<string> PlainConstructions(string path)
    {
        var found = new List<string>();

        using var stream = File.OpenRead(path);

        try
        {
            using var pe = new PEReader(stream);

            if (pe.HasMetadata)
            {
                Scan(pe, found);
            }
        }
        catch (BadImageFormatException)
        {
            // Not a managed assembly: nothing to look at.
        }

        return found;
    }

    private static void Scan(PEReader pe, List<string> found)
    {
        var reader = pe.GetMetadataReader();
        var constructors = new HashSet<int>();

        foreach (var handle in reader.MemberReferences)
        {
            var member = reader.GetMemberReference(handle);

            if (reader.GetString(member.Name) == ".ctor" && member.Parent.Kind == HandleKind.TypeReference)
            {
                var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);

                if (reader.GetString(type.Name) == "GraphQLException" && reader.GetString(type.Namespace) == "HotChocolate")
                {
                    constructors.Add(MetadataTokens.GetToken(handle));
                }
            }
        }

        if (constructors.Count == 0)
        {
            return;
        }

        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);

            if (method.RelativeVirtualAddress == 0)
            {
                continue;
            }

            var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;

            if (Constructs(il, constructors))
            {
                var owner = reader.GetTypeDefinition(method.GetDeclaringType());

                found.Add($"{reader.GetString(owner.Name)}.{reader.GetString(method.Name)}");
            }
        }
    }

    private static bool Constructs(byte[] il, HashSet<int> constructors)
    {
        var position = 0;

        while (position < il.Length)
        {
            var code = il[position] == 0xFE ? s_opCodes[(short)(0xFE00 | il[position + 1])] : s_opCodes[il[position]];

            position += code.Size;

            if (code == OpCodes.Newobj && constructors.Contains(BitConverter.ToInt32(il, position)))
            {
                return true;
            }

            position += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, position),
                _ => 4
            };
        }

        return false;
    }

    private static IEnumerable<string> SourceFiles()
    {
        var separator = System.IO.Path.DirectorySeparatorChar;

        return Directory.EnumerateFiles(System.IO.Path.Combine(Root(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal));
    }

    private static string Root()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(folder.FullName, "HotChocolate.Data.Athena.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new FileNotFoundException($"HotChocolate.Data.Athena.slnx was not found in any folder above {AppContext.BaseDirectory}.");
    }
}
