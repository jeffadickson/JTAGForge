using JTAGForge.Bsdl;
using RailwayForge;
using Xunit;

namespace JTAGForge.UnitTests;

internal static class Fixtures
{
    public static string FixturePath(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    public static string BenchText => File.ReadAllText(FixturePath("gw2a_18_pg256_bench.bsd"));

    public static string AcText => File.ReadAllText(FixturePath("ac1149_6_sample.bsd"));

    public static BsdlModel Bench() => Ok(BsdlParser.Parse(BenchText));

    public static BsdlModel Ac() => Ok(BsdlParser.Parse(AcText));

    public static T Ok<T>(Result<T, JtagError> result)
    {
        Assert.True(result.TryGetValue(out T? value, out JtagError? error), error?.Message);
        return value!;
    }

    public static JtagError Err<T>(Result<T, JtagError> result)
    {
        Assert.True(result.TryGetError(out JtagError? error), "Expected a failure but the operation succeeded.");
        return error!;
    }
}
