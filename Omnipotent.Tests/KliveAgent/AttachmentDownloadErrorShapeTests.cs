using System.Net;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent;

namespace Omnipotent.Tests.KliveAgent;

/// <summary>
/// GET /kliveagent/attachments/download answers a bad identifier with 400. It used to serialise the
/// exception through ErrorInformation, whose StackTrace field printed absolute host paths
/// (KliveAgentRoutes.cs:546). These tests pin that a caller's mistake gets the message only, and that
/// anything else still gets the diagnostic shape.
/// </summary>
public class AttachmentDownloadErrorShapeTests
{
    private const string HostPathMarker = "Omnipotent";

    [Fact]
    public void BadIdentifier_Answers400WithMessageAndNoStackTrace()
    {
        // Thrown for real so the exception carries a populated StackTrace, exactly as on the live route.
        ArgumentException thrown;
        try { throw new ArgumentException("Invalid attachment identifier."); }
        catch (ArgumentException ex) { thrown = ex; }
        Assert.False(string.IsNullOrEmpty(thrown.StackTrace));

        var (body, code) = KliveAgentRoutes.AttachmentDownloadFailure(thrown);
        var json = JObject.Parse(body);

        Assert.Equal(HttpStatusCode.BadRequest, code);
        Assert.Equal("Invalid attachment identifier.", (string?)json["error"]);
        Assert.DoesNotContain("StackTrace", body);
        Assert.DoesNotContain(HostPathMarker, body);
        Assert.DoesNotContain(".cs:line", body);
        Assert.Single(json.Properties());
    }

    [Fact]
    public void BadIdentifierFromAttachmentStore_LeaksNoHostPath()
    {
        string root = Path.Combine(Path.GetTempPath(), "kliveagent-download-shape-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new KliveAgentAttachments(root);
            ArgumentException thrown = Assert.Throws<ArgumentException>(() => store.Get("../escape", "not-an-id"));

            var (body, code) = KliveAgentRoutes.AttachmentDownloadFailure(thrown);
            var json = JObject.Parse(body);

            Assert.Equal(HttpStatusCode.BadRequest, code);
            Assert.Equal("Invalid attachment identifier.", (string?)json["error"]);
            Assert.DoesNotContain("StackTrace", body);
            Assert.DoesNotContain(HostPathMarker, body);
            Assert.DoesNotContain(".cs:line", body);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void UnexpectedFailure_KeepsDiagnosticErrorInformationShape()
    {
        InvalidOperationException thrown;
        try { throw new InvalidOperationException("disk on fire"); }
        catch (InvalidOperationException ex) { thrown = ex; }

        var (body, code) = KliveAgentRoutes.AttachmentDownloadFailure(thrown);
        var json = JObject.Parse(body);

        Assert.Equal(HttpStatusCode.BadRequest, code);
        Assert.Equal("disk on fire", (string?)json["Message"]);
        Assert.Contains("AttachmentDownloadErrorShapeTests", (string?)json["StackTrace"]);
        Assert.Equal("System.InvalidOperationException", (string?)json["ExceptionType"]);
    }
}
