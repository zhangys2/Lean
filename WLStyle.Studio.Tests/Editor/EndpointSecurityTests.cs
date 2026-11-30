using System.Reflection;
using NUnit.Framework;
using WLStyle.Studio.Editor;

namespace WLStyle.Studio.Tests.Editor;

[TestFixture]
public class EndpointSecurityTests
{
    [TestCase("EditorRequestTooLargeException", 413)]
    [TestCase("EditorCompileBusyException", 429)]
    public void RequestLimitAndBusyErrorsMapToClientStatuses(string exceptionName, int expectedStatus)
    {
        var assembly = typeof(StrategyWorkspace).Assembly;
        var endpointType = assembly.GetType("WLStyle.Studio.Api.EditorEndpoints");
        Assert.That(endpointType, Is.Not.Null);
        var exceptionType = assembly.GetType($"WLStyle.Studio.Editor.{exceptionName}");
        Assert.That(exceptionType, Is.Not.Null);
        if (endpointType is null || exceptionType is null)
        {
            return;
        }

        var method = endpointType.GetMethod("TryClientError", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.That(method, Is.Not.Null);
        if (method is null)
        {
            return;
        }

        var exception = Activator.CreateInstance(exceptionType, ["regression"]);
        var args = new object?[] { exception, 0 };
        var handled = (bool)method.Invoke(null, args)!;
        Assert.That(handled, Is.True);
        Assert.That(args[1], Is.EqualTo(expectedStatus));
    }
}
