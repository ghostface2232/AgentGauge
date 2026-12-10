using System.Xml.Linq;
using Gauge.Services;

namespace Gauge.Tests;

public sealed class UsageNotificationServiceTests
{
    [Fact]
    public void AumidUsesTheExecutablePathWithForwardSlashes()
    {
        Assert.Equal("C:/Users/Test/AppData/Local/Programs/Gauge/Gauge.exe",
            ToastAppIdentity.FromExecutablePath(@"C:\Users\Test\AppData\Local\Programs\Gauge\Gauge.exe"));
    }

    [Fact]
    public void AumidHashesOnlyPathsLongerThan129Characters()
    {
        var folder = new string('가', 116);
        Assert.Equal($"C:/{folder}/Gauge.exe",
            ToastAppIdentity.FromExecutablePath($@"C:\{folder}\Gauge.exe"));
        Assert.Equal("B727AD7E9BF31033E9105C2D8F33B82592F42421",
            ToastAppIdentity.FromExecutablePath($@"C:\{folder}가\Gauge.exe"));
    }

    [Fact]
    public void ToastXmlEscapesBothTextElements()
    {
        const string title = "Claude 5시간 <90%> & more";
        const string message = "Resets in <2 hours & 30 minutes";

        var toast = XElement.Parse(UsageNotificationService.BuildToastXml(title, message));
        Assert.Equal("toast", toast.Name.LocalName);
        var visual = Assert.Single(toast.Elements());
        Assert.Equal("visual", visual.Name.LocalName);
        var binding = Assert.Single(visual.Elements());
        Assert.Equal("binding", binding.Name.LocalName);
        Assert.Equal("ToastGeneric", (string?)binding.Attribute("template"));
        Assert.Collection(binding.Elements(),
            text => Assert.True(XNode.DeepEquals(new XElement("text", title), text)),
            text => Assert.True(XNode.DeepEquals(new XElement("text", message), text)));
    }
}
