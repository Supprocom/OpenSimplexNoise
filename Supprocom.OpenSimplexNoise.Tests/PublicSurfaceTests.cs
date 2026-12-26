using System.Reflection;

namespace Supprocom.OpenSimplexNoise.Tests;

/// <summary>Checks the released type identity and public member signatures.</summary>
public sealed class PublicSurfaceTests
{
    /// <summary>Preserves the published constructors, constants, and sampling overloads.</summary>
    [Fact]
    public void OpenSimplexNoisePreservesConstructorsAndEvaluateOverloads()
    {
        Type type = typeof(global::Supprocom.OpenSimplexNoise.OpenSimplexNoise);
        AssemblyName assemblyName = type.Assembly.GetName();
        ConstructorInfo[] constructors = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public);
        MethodInfo[] instanceMethods = type.GetMethods(
            BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public);
        MethodInfo[] staticMethods = type.GetMethods(
            BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public);

        Assert.True(type.IsPublic);
        Assert.Equal("Supprocom.OpenSimplexNoise.OpenSimplexNoise", type.FullName);
        Assert.Equal("Supprocom.OpenSimplexNoise", assemblyName.Name);
        Assert.Equal(ExpectedAssemblyVersion(), assemblyName.Version);
        Assert.Equal(2, constructors.Length);
        Assert.Contains(constructors, constructor => constructor.GetParameters().Length == 0);
        Assert.Contains(constructors, constructor => HasParameters(constructor, typeof(long)));
        Assert.Equal(9, instanceMethods.Length);
        Assert.Contains(instanceMethods, method => IsEvaluate(method, typeof(double), typeof(double)));
        Assert.Contains(instanceMethods, method =>
            IsEvaluate(method, typeof(double), typeof(double), typeof(double)));
        Assert.Contains(instanceMethods, method =>
            IsEvaluate(method, typeof(double), typeof(double), typeof(double), typeof(double)));
        AssertBatchMethods(instanceMethods);
        AssertStaticMethods(staticMethods);
        Assert.Equal(256, global::Supprocom.OpenSimplexNoise.OpenSimplexNoise.PermutationTableLength);
        Assert.Equal(256, global::Supprocom.OpenSimplexNoise.OpenSimplexNoise.SourceScratchLength);
    }

    private static Version ExpectedAssemblyVersion()
    {
        string value = typeof(PublicSurfaceTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => string.Equals(attribute.Key, "LibraryVersion", StringComparison.Ordinal))
            .Value ?? throw new InvalidOperationException("Missing LibraryVersion metadata.");
        var version = Version.Parse(value);
        return new Version(version.Major, version.Minor, version.Build, 0);
    }

    private static void AssertStaticMethods(MethodInfo[] staticMethods)
    {
        Assert.Equal(4, staticMethods.Length);
        Assert.Contains(staticMethods, method =>
            string.Equals(method.Name, "Initialize", StringComparison.Ordinal) &&
            method.ReturnType == typeof(void) &&
            HasParameters(
                method,
                typeof(long),
                typeof(Span<byte>),
                typeof(Span<byte>),
                typeof(Span<byte>),
                typeof(Span<byte>),
                typeof(Span<byte>)));
        Assert.Contains(staticMethods, method =>
            IsEvaluate(
                method,
                typeof(ReadOnlySpan<byte>),
                typeof(ReadOnlySpan<byte>),
                typeof(double),
                typeof(double)));
        Assert.Contains(staticMethods, method =>
            IsEvaluate(
                method,
                typeof(ReadOnlySpan<byte>),
                typeof(ReadOnlySpan<byte>),
                typeof(double),
                typeof(double),
                typeof(double)));
        Assert.Contains(staticMethods, method =>
            IsEvaluate(
                method,
                typeof(ReadOnlySpan<byte>),
                typeof(ReadOnlySpan<byte>),
                typeof(double),
                typeof(double),
                typeof(double),
                typeof(double)));
    }

    private static bool HasParameters(MethodBase method, params Type[] parameterTypes)
    {
        return method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(parameterTypes);
    }

    private static void AssertBatchMethods(MethodInfo[] instanceMethods)
    {
        Assert.Contains(instanceMethods, method =>
            IsBatchMethod(
                method,
                "Evaluate",
                [("x", typeof(ReadOnlySpan<double>)), ("y", typeof(ReadOnlySpan<double>)), ("destination", typeof(Span<double>))]));
        Assert.Contains(instanceMethods, method =>
            IsBatchMethod(
                method,
                "Evaluate",
                [("x", typeof(ReadOnlySpan<double>)), ("y", typeof(ReadOnlySpan<double>)), ("z", typeof(ReadOnlySpan<double>)), ("destination", typeof(Span<double>))]));
        Assert.Contains(instanceMethods, method =>
            IsBatchMethod(
                method,
                "Evaluate",
                [("x", typeof(ReadOnlySpan<double>)), ("y", typeof(ReadOnlySpan<double>)), ("z", typeof(ReadOnlySpan<double>)), ("w", typeof(ReadOnlySpan<double>)), ("destination", typeof(Span<double>))]));
        Assert.Contains(instanceMethods, method =>
            IsBatchMethod(
                method,
                "EvaluateGrid",
                [("x", typeof(double)), ("y", typeof(double)), ("stepX", typeof(double)), ("stepY", typeof(double)), ("countX", typeof(int)), ("countY", typeof(int)), ("destination", typeof(Span<double>))]));
        Assert.Contains(instanceMethods, method =>
            IsBatchMethod(
                method,
                "EvaluateGrid",
                [("x", typeof(double)), ("y", typeof(double)), ("z", typeof(double)), ("stepX", typeof(double)), ("stepY", typeof(double)), ("stepZ", typeof(double)), ("countX", typeof(int)), ("countY", typeof(int)), ("countZ", typeof(int)), ("destination", typeof(Span<double>))]));
        Assert.Contains(instanceMethods, method =>
            IsBatchMethod(
                method,
                "EvaluateGrid",
                [("x", typeof(double)), ("y", typeof(double)), ("z", typeof(double)), ("w", typeof(double)), ("stepX", typeof(double)), ("stepY", typeof(double)), ("stepZ", typeof(double)), ("stepW", typeof(double)), ("countX", typeof(int)), ("countY", typeof(int)), ("countZ", typeof(int)), ("countW", typeof(int)), ("destination", typeof(Span<double>))]));
    }

    private static bool IsBatchMethod(MethodInfo method, string name, (string Name, Type Type)[] expectedParameters)
    {
        if (!string.Equals(method.Name, name, StringComparison.Ordinal) || method.ReturnType != typeof(void))
        {
            return false;
        }

        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length != expectedParameters.Length)
        {
            return false;
        }

        for (int index = 0; index < parameters.Length; index++)
        {
            if (!string.Equals(parameters[index].Name, expectedParameters[index].Name, StringComparison.Ordinal) ||
                parameters[index].ParameterType != expectedParameters[index].Type)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsEvaluate(MethodInfo method, params Type[] parameterTypes)
    {
        return string.Equals(method.Name, "Evaluate", StringComparison.Ordinal) && method.ReturnType == typeof(double) && HasParameters(method, parameterTypes);
    }
}
