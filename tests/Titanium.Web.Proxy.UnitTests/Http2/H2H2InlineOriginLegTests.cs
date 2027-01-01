using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class H2H2InlineOriginLegTests
{
    [TestMethod]
    public void ReconstructedResponseStatusLineEndsWithCrlf()
    {
        var type = typeof(H2H2InlineOriginLeg);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var leg = (H2H2InlineOriginLeg)RuntimeHelpers.GetUninitializedObject(type);
        var response = new byte[256];
        type.GetField("response", flags)!.SetValue(leg, response);
        type.GetField("responseHeaders", flags)!.SetValue(leg, new List<(string Name, string Value)>());
        type.GetField("responseBody", flags)!.SetValue(leg, Array.Empty<byte>());
        type.GetField("responseStatus", flags)!.SetValue(leg, 200);
        type.GetMethod("CompleteResponse", flags)!.Invoke(leg, null);
        var end = (int)type.GetField("responseEnd", flags)!.GetValue(leg)!;
        Assert.AreEqual("HTTP/1.1 200 OK\r\ncontent-length: 0\r\n\r\n", Encoding.ASCII.GetString(response, 0, end));
    }
}
