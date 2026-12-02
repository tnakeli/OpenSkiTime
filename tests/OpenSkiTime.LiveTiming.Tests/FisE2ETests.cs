using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using OpenSkiTime.LiveTiming.Client;
using OpenSkiTime.LiveTiming.Harness;
using OpenSkiTime.LiveTiming.Publishing;
using Xunit;

namespace OpenSkiTime.LiveTiming.Tests;

[Collection("Live timing processes")]
public sealed class FisE2ETests
{
    [Fact]
    public async Task TcpWireAcknowledgementsFragmentationCorrectionsAndReconnectRestoreAllRuns()
    {
        using var stop=new CancellationTokenSource();
        using var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
        var port=((IPEndPoint)listener.LocalEndpoint).Port;
        var messages=new ConcurrentQueue<string>(); var connections=0;
        var rejectAnnouncement = false;
        var rejectClear = false;
        var mismatchClear = 0;
        var rejectRaceInfo = 0;
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server=Task.Run(async()=>
        {
            try
            {
                while(!stop.IsCancellationRequested)
                {
                    using var tcp=await listener.AcceptTcpClientAsync(stop.Token); Interlocked.Increment(ref connections);
                    var stream=tcp.GetStream();
                    using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                    var buffer=new char[4096]; var pending="";
                    while(!stop.IsCancellationRequested)
                    {
                        var count=await reader.ReadAsync(buffer,stop.Token); if(count==0) { break; }
                        pending+=new string(buffer,0,count);
                        var end=pending.IndexOf("</livetiming>",StringComparison.Ordinal);
                        if(end<0) { continue; } end+="</livetiming>".Length;
                        var xml=pending[..end]; pending=pending[end..]; messages.Enqueue(xml);
                        var root = XDocument.Parse(xml).Root!;
                        if (root.Element("message")?.Element("text")?.Value == "Wait for race result" && stalled.TrySetResult())
                        { continue; }
                        if (root.Element("message")?.Element("text")?.Value == "Delayed acknowledgement" && delayed.TrySetResult())
                        { await Task.Delay(220, stop.Token); }
                        var sequence=(string)root.Attribute("sequence")!;
                        var error = Volatile.Read(ref rejectAnnouncement) && root.Element("message") is { } message
                            ? new XElement("error", message.Value + " pw-test").ToString(SaveOptions.DisableFormatting) : "";
                        if (root.Element("raceinfo") is not null && Interlocked.Exchange(ref rejectRaceInfo, 0) == 1)
                        { error = "<error>Reject this replay packet once</error>"; }
                        if (root.Element("command")?.Element("clear") is not null && Volatile.Read(ref rejectClear))
                        { error = "<error>Reset rejected</error>"; }
                        if (root.Element("command")?.Element("clear") is not null && Interlocked.Exchange(ref mismatchClear, 0) == 1)
                        { sequence = "0"; }
                        var reply=Encoding.UTF8.GetBytes($"<?xml version=\"1.0\" encoding=\"UTF-8\"?><livetiming sequence=\"{sequence}\">{error}</livetiming>");
                        await stream.WriteAsync(reply.AsMemory(0,17),stop.Token); await Task.Delay(2,stop.Token);
                        await stream.WriteAsync(reply.AsMemory(17),stop.Token);
                    }
                }
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
            catch(IOException) when(stop.IsCancellationRequested) { }
            // Teardown can stop the listener just after the loop checked for cancellation.
            catch(ObjectDisposedException) when(stop.IsCancellationRequested) { }
        },stop.Token);
        var logs=new List<string>();
        await using var publisher=new FisPublisher(new FisTcpTransport("127.0.0.1",port,logs.Add),"pw-test");
        var state=SyntheticRace.Create(18); await publisher.PublishAsync(state,true,CancellationToken.None);
        foreach(var next in SyntheticRace.Simulate(state)) { state=next; await publisher.PublishAsync(state,false,CancellationToken.None); }
        state=SyntheticRace.Update(state,1,LiveStatus.Finished,5012); await publisher.PublishAsync(state,false,CancellationToken.None);
        var first=state.Runs[0];
        state=state with { CurrentRun=2,Runs=[first,first with { Number=2,Results=first.Results.Select(r=>r with { Status=LiveStatus.Ready,Hundredths=null,StartedAt=null,Intermediates=null }).ToArray() }] };
        publisher.Disconnect(); await publisher.PublishAsync(state,true,CancellationToken.None);
        state = SyntheticRace.Update(state, 1, LiveStatus.Finished, 6000);
        await publisher.PublishAsync(state, false, CancellationToken.None);
        state = SyntheticRace.Update(state, 2, LiveStatus.Finished, 5900);
        await publisher.PublishAsync(state, false, CancellationToken.None);
        // Correct run 1 while run 2's rows stay unchanged: the server must receive both runs again.
        var beforeCorrection = messages.Count;
        var changedFirst = first with { Results = first.Results.Select(r => r.Bib == 1 ? r with { Hundredths = 7000 } : r).ToArray() };
        state = state with { Version = state.Version + 1, Runs = [changedFirst, state.Runs[1]] };
        await publisher.PublishAsync(state, false, CancellationToken.None);
        var restored = messages.Skip(beforeCorrection).Select(XDocument.Parse).ToArray();
        Assert.Contains(restored, d => d.Root!.Element("startlist")?.Attribute("runno")?.Value == "1");
        Assert.Contains(restored, d => d.Root!.Element("startlist")?.Attribute("runno")?.Value == "2");
        Assert.Contains(restored, d => d.Root!.Elements("raceevent").Elements("finish").Any(e => e.Attribute("bib")?.Value == "1" && e.Element("time")?.Value == "1:10.00"));
        var runTwoFinish = restored.SelectMany(d => d.Root!.Elements("raceevent").Elements("finish")).Last(e => e.Attribute("bib")?.Value == "1");
        Assert.Equal("1:00.00", runTwoFinish.Element("time")!.Value);
        Assert.Equal("2", runTwoFinish.Element("rank")!.Value);
        Assert.Equal("13.26", runTwoFinish.Element("diff")!.Value);
        await publisher.KeepAliveAsync(CancellationToken.None);
        Assert.Equal(2,connections);
        ValidateProtocol(messages.ToArray());
        Assert.DoesNotContain(logs,l=>l.Contains("pw-test",StringComparison.Ordinal));
        // Default logs describe message structure only: no racer names, clubs or FIS codes.
        Assert.Contains(messages,m=>m.Contains("TEST1",StringComparison.Ordinal)&&m.Contains("990001",StringComparison.Ordinal));
        Assert.DoesNotContain(logs,l=>l.Contains("TEST1",StringComparison.Ordinal)||l.Contains("Synthetic",StringComparison.Ordinal)
            ||l.Contains("Test Club",StringComparison.Ordinal)||l.Contains("990001",StringComparison.Ordinal));
        Assert.Contains(logs,l=>l.StartsWith("FIS TCP TX sequence=",StringComparison.Ordinal)&&l.Contains("startlist run=1 items=18",StringComparison.Ordinal));
        Assert.Contains(logs,l=>l.Contains("finish#1(correction)",StringComparison.Ordinal));
        Assert.Contains(messages,m=>m.Contains("correction=\"y\"",StringComparison.Ordinal));
        var docs=messages.Select(XDocument.Parse).ToArray();
        Assert.Contains(docs,d=>d.Root!.Element("keepalive") is not null);
        Assert.Equal(3,docs.Count(d=>d.Root!.Element("startlist")?.Attribute("runno")?.Value=="1"));
        Assert.Contains(docs,d=>d.Root!.Element("startlist")?.Attribute("runno")?.Value=="2");
        await VerifyAnnouncements(publisher, state, messages, reject => Volatile.Write(ref rejectAnnouncement, reject));
        Assert.DoesNotContain(logs, line => line.Contains("Départ", StringComparison.Ordinal) || line.Contains("pw-test", StringComparison.Ordinal));
        await publisher.DisposeAsync();

        await using var worker = new PublisherProcess();
        await worker.StartAsync(ProcessFixture.Artifact("Worker"),
            new(PublisherKind.FisTcp, "127.0.0.1", "pw-test", port), ProcessFixture.Host);
        worker.OfferDocuments(new(Guid.NewGuid(), [new("start-list.pdf", "Synthetic PDF", "missing.pdf", new string('0', 64), null)]));
        worker.OfferPreDraw(new(1, state.Competition, [], state.UpdatedAt)
            { Announcements = [new(1, "Pre-draw notice", state.UpdatedAt)] });
        var beforeDraw = messages.Count;
        await Task.Delay(350);
        Assert.Equal(beforeDraw, messages.Count);
        worker.Offer(state);
        await ProcessFixture.Until(() => worker.Health.LastSuccessfulPublish is not null);
        Assert.Null(worker.Health.PdfStatus);
        var beforeAnnouncement = worker.Health;
        var wireCount = messages.Count;
        var posted = state with
        {
            Version = state.Version + 1,
            UpdatedAt = state.UpdatedAt.AddSeconds(1),
            Announcements = [new(1, "Wait for race result", state.UpdatedAt)]
        };
        worker.Offer(posted);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(beforeAnnouncement.LastSuccessfulPublish, worker.Health.LastSuccessfulPublish);
        Assert.Equal(beforeAnnouncement.LastConnected, worker.Health.LastConnected);
        Assert.Equal(beforeAnnouncement.LastEvent, worker.Health.LastEvent);
        Assert.Equal(wireCount + 1, messages.Count);

        var finished = SyntheticRace.Update(posted, 3, LiveStatus.Finished, 6200);
        worker.Offer(finished);
        await ProcessFixture.Until(() => worker.Health.LastEvent == finished.UpdatedAt).WaitAsync(TimeSpan.FromSeconds(4));
        var raceUpdate = messages.Skip(wireCount).Select(XDocument.Parse).ToArray();
        Assert.Empty(raceUpdate.SelectMany(d => d.Descendants("clear")));
        Assert.Contains(raceUpdate.SelectMany(message => message.Descendants("finish")),
            finish => finish.Attribute("bib")?.Value == "3");

        Volatile.Write(ref rejectAnnouncement, true);
        worker.Offer(finished with { Version = finished.Version + 1, Announcements = [new(2, "Failed notice", finished.UpdatedAt)] });
        await ProcessFixture.Until(() => worker.Health.Notice?.Contains("not acknowledged", StringComparison.Ordinal) == true);
        Assert.Equal(PublisherState.Running, worker.Health.State);
        var laterFinish = SyntheticRace.Update(finished, 4, LiveStatus.Finished, 6300) with
        { Version = finished.Version + 2, Announcements = [new(2, "Failed notice", finished.UpdatedAt)] };
        worker.Offer(laterFinish);
        await ProcessFixture.Until(() => worker.Health.LastEvent == laterFinish.UpdatedAt).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Contains(messages.Skip(wireCount).SelectMany(m => XDocument.Parse(m).Descendants("finish")),
            finish => finish.Attribute("bib")?.Value == "4" && finish.Element("time")?.Value == "1:03.00");
        Volatile.Write(ref rejectAnnouncement, false);
        await ProcessFixture.Until(() => worker.Health.Notice is null);

        var rejectionMark = messages.Count;
        Volatile.Write(ref rejectClear, true);
        await worker.CommandAsync("refresh");
        await ProcessFixture.Until(() => worker.Health.Notice?.Contains("reset failed", StringComparison.Ordinal) == true);
        Assert.Equal(PublisherState.Running, worker.Health.State);
        var afterRejectedReset = SyntheticRace.Update(laterFinish, 5, LiveStatus.Finished, 6350);
        worker.Offer(afterRejectedReset);
        await ProcessFixture.Until(() => worker.Health.LastEvent == afterRejectedReset.UpdatedAt);
        var rejectedReplay = messages.Skip(rejectionMark).Select(XDocument.Parse).ToArray();
        Assert.Single(rejectedReplay.SelectMany(d => d.Descendants("clear")));
        Assert.DoesNotContain(rejectedReplay, d => d.Root!.Element("message") is not null);
        Assert.Contains(rejectedReplay.SelectMany(d => d.Descendants("finish")), finish => finish.Attribute("bib")?.Value == "5");

        Volatile.Write(ref rejectAnnouncement, true);
        worker.Offer(afterRejectedReset with
        {
            Version = afterRejectedReset.Version + 1,
            Announcements = [new(3, "Notice rejected after reset failure", afterRejectedReset.UpdatedAt)]
        });
        await ProcessFixture.Until(() => worker.Health.Notice?.Contains("not acknowledged", StringComparison.Ordinal) == true);
        Assert.Contains("reset failed", worker.Health.Notice, StringComparison.Ordinal);
        Volatile.Write(ref rejectAnnouncement, false);
        afterRejectedReset = afterRejectedReset with { Version = afterRejectedReset.Version + 2 };
        worker.Offer(afterRejectedReset);
        await ProcessFixture.Until(() => worker.Health.Notice?.Contains("not acknowledged", StringComparison.Ordinal) == false);
        Assert.Contains("reset failed", worker.Health.Notice, StringComparison.Ordinal);
        Volatile.Write(ref rejectClear, false);
        laterFinish = afterRejectedReset;

        var uncertainMark = messages.Count;
        Interlocked.Exchange(ref mismatchClear, 1);
        await worker.CommandAsync("refresh");
        await ProcessFixture.Until(() => worker.Health.Notice?.Contains("did not confirm the reset", StringComparison.Ordinal) == true);
        Assert.Equal(PublisherState.Running, worker.Health.State);
        await ProcessFixture.Until(() => messages.Skip(uncertainMark).Any(m => XDocument.Parse(m).Root!.Element("message") is not null));
        var uncertainReplay = messages.Skip(uncertainMark).Select(XDocument.Parse).ToArray();
        Assert.Single(uncertainReplay.SelectMany(d => d.Descendants("clear")));
        Assert.Equal(["1", "2"], uncertainReplay.SelectMany(d => d.Descendants("startlist")).Select(list => list.Attribute("runno")!.Value));

        var replayMark = messages.Count;
        var beforeReplay = worker.Health.LastSuccessfulPublish;
        Interlocked.Exchange(ref rejectRaceInfo, 1);
        await worker.CommandAsync("refresh");
        await ProcessFixture.Until(() => worker.Health.LastSuccessfulPublish > beforeReplay);
        await ProcessFixture.Until(() => messages.Skip(replayMark).Any(m => XDocument.Parse(m).Root!.Element("message") is not null));
        var replay = messages.Skip(replayMark).Select(XDocument.Parse).ToArray();
        Assert.NotNull(replay[0].Root!.Element("command")?.Element("clear"));
        Assert.Single(replay.SelectMany(d => d.Descendants("clear")));
        Assert.Equal(2, replay.Count(d => d.Root!.Element("raceinfo") is not null));
        Assert.Equal(["1", "2"], replay.SelectMany(d => d.Descendants("startlist")).Select(list => list.Attribute("runno")!.Value));
        Assert.Contains(replay.SelectMany(d => d.Descendants("finish")), finish => finish.Attribute("bib")?.Value == "4");
        Assert.Equal("Failed notice", replay[^1].Root!.Element("message")?.Element("text")?.Value);

        var fallback = Assert.Single(laterFinish.Announcements!);
        Volatile.Write(ref rejectAnnouncement, true);
        worker.Offer(laterFinish with
        {
            Version = laterFinish.Version + 1,
            Announcements = [new(3, "Rejected replacement", fallback.PostedAt.AddSeconds(1)), fallback]
        });
        await ProcessFixture.Until(() => worker.Health.Notice is not null);
        var fallbackMark = messages.Count;
        Volatile.Write(ref rejectAnnouncement, false);
        worker.Offer(laterFinish with { Version = laterFinish.Version + 2 });
        await ProcessFixture.Until(() => worker.Health.Notice is null).WaitAsync(TimeSpan.FromMilliseconds(1750));
        Assert.Equal("Failed notice", Assert.Single(messages.Skip(fallbackMark).SelectMany(m => XDocument.Parse(m).Descendants("text"))).Value);

        var beforeWithdrawal = worker.Health;
        var withdrawalMark = messages.Count;
        var withdrawn = laterFinish with { Version = laterFinish.Version + 3, UpdatedAt = laterFinish.UpdatedAt.AddSeconds(1), Announcements = null };
        worker.Offer(withdrawn);
        await ProcessFixture.Until(() => !ReferenceEquals(beforeWithdrawal, worker.Health));
        Assert.Equal(withdrawalMark, messages.Count);
        var afterWithdrawal = SyntheticRace.Update(withdrawn, 6, LiveStatus.Finished, 6420);
        worker.Offer(afterWithdrawal);
        await ProcessFixture.Until(() => worker.Health.LastEvent == afterWithdrawal.UpdatedAt);
        var withdrawalWire = messages.Skip(withdrawalMark).Select(XDocument.Parse).ToArray();
        Assert.DoesNotContain(withdrawalWire.SelectMany(d => d.Descendants()), e => e.Name == "message" || e.Name == "clear");
        Assert.Contains(withdrawalWire.SelectMany(d => d.Descendants("finish")), finish => finish.Attribute("bib")?.Value == "6");

        var delayMark = messages.Count;
        var notice = afterWithdrawal with
        { Version = afterWithdrawal.Version + 1, Announcements = [new(4, "Delayed acknowledgement", afterWithdrawal.UpdatedAt)] };
        worker.Offer(notice);
        await delayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var bib in new[] { 7, 8, 9 })
        {
            notice = SyntheticRace.Update(notice, bib, LiveStatus.Finished, 6500 + bib);
            worker.Offer(notice);
            await Task.Delay(50);
        }
        await ProcessFixture.Until(() => worker.Health.LastEvent == notice.UpdatedAt);
        await Task.Delay(350);
        var delayedWire = messages.Skip(delayMark).Select(XDocument.Parse).ToArray();
        Assert.Single(delayedWire.SelectMany(d => d.Descendants("message")));
        foreach (var bib in new[] { "7", "8", "9" })
        { Assert.Contains(delayedWire.SelectMany(d => d.Descendants("finish")), finish => finish.Attribute("bib")?.Value == bib); }
        await worker.DisposeAsync();
        stop.Cancel(); listener.Stop(); await server;
    }
    [Fact]
    public async Task HttpsRealTlsPostsRawUtf8ChecksSequenceAndRejectsProtocolErrors()
    {
        using var key=RSA.Create(2048);
        var request=new CertificateRequest("CN=localhost",key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        var san=new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Loopback); request.CertificateExtensions.Add(san.Build());
        using var generated=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        using var certificate=X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx),null);
        var port=ProcessFixture.Port(); var messages=new ConcurrentQueue<string>(); var reject=false; var rejectAnnouncement=false;
        var clearReply = 0;
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o=>o.Listen(IPAddress.Loopback,port,o=>o.UseHttps(certificate)));
        await using var app=builder.Build();
        app.MapPost("/al/",async (HttpContext context)=>
        {
            Assert.StartsWith("text/plain",context.Request.ContentType);
            using var reader=new StreamReader(context.Request.Body); var xml=await reader.ReadToEndAsync(); messages.Enqueue(xml);
            var root = XDocument.Parse(xml).Root!;
            var seq=(string)root.Attribute("sequence")!;
            context.Response.ContentType="application/xml";
            if (root.Element("command")?.Element("clear") is not null)
            {
                var mode = Interlocked.Exchange(ref clearReply, 0);
                if (mode != 0)
                {
                    context.Response.StatusCode = mode == 1 ? 401 : 400;
                    var reply = mode switch
                    {
                        1 => $"<livetiming sequence=\"{seq}\"><error>Rejected</error></livetiming>",
                        2 => "<livetiming sequence=\"0\"><error>Unrelated error</error></livetiming>",
                        _ => $"<livetiming sequence=\"{seq}\"/>"
                    };
                    await context.Response.WriteAsync(reply);
                    return;
                }
            }
            if(reject) { context.Response.StatusCode=400; await context.Response.WriteAsync("<livetiming><error>Rejected</error></livetiming>"); }
            else if (Volatile.Read(ref rejectAnnouncement) && root.Element("message") is { } message)
            {
                var reply = new XElement("livetiming", new XAttribute("sequence", seq), new XElement("error", message.Value + " pw-test"));
                await context.Response.WriteAsync(reply.ToString(SaveOptions.DisableFormatting));
            }
            else { await context.Response.WriteAsync($"<livetiming sequence=\"{seq}\"/>"); }
        });
        await app.StartAsync();
        var logs=new List<string>();
        using var handler=new HttpClientHandler { AllowAutoRedirect=false,ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert?.Thumbprint==certificate.Thumbprint };
        await using var publisher=new FisPublisher(new FisHttpsTransport($"https://127.0.0.1:{port}/al/",logs.Add,handler,wireTrace:true),"pw-test");
        var state=SyntheticRace.Create(18); await publisher.PublishAsync(state,true,CancellationToken.None);
        foreach(var next in SyntheticRace.Simulate(state)) { state=next; await publisher.PublishAsync(state,false,CancellationToken.None); }
        ValidateProtocol(messages.ToArray());
        await VerifyAnnouncements(publisher, state, messages, rejectMessage => Volatile.Write(ref rejectAnnouncement, rejectMessage));
        Assert.DoesNotContain(logs,l=>l.Contains("pw-test",StringComparison.Ordinal) || l.Contains("Départ",StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Contains("[REDACTED]", StringComparison.Ordinal) && l.Contains("TEST1", StringComparison.Ordinal));
        Assert.Contains(logs, l => l.Contains("message items=1", StringComparison.Ordinal));
        Interlocked.Exchange(ref clearReply, 1);
        var rejected = await Assert.ThrowsAsync<FisClearException>(() => publisher.ClearAndReplayAsync(state, CancellationToken.None));
        Assert.False(rejected.MayHaveApplied);
        Interlocked.Exchange(ref clearReply, 2);
        var unconfirmed = await Assert.ThrowsAsync<FisClearException>(() => publisher.ClearAndReplayAsync(state, CancellationToken.None));
        Assert.True(unconfirmed.MayHaveApplied);
        Interlocked.Exchange(ref clearReply, 3);
        await publisher.ClearAndReplayAsync(state, CancellationToken.None);
        Assert.NotNull(XDocument.Parse(messages.Last()).Root!.Element("raceevent"));
        reject=true; await Assert.ThrowsAsync<HttpRequestException>(()=>publisher.KeepAliveAsync(CancellationToken.None));
        Assert.Throws<IOException>(()=>FisProtocol.ValidateAck("<livetiming sequence=\"wrong\"/>",1));
        Assert.Throws<IOException>(()=>FisProtocol.ValidateAck("<livetiming sequence=\"1\"><error>Rejected</error></livetiming>",1));
        await app.StopAsync();
    }

    private static async Task VerifyAnnouncements(FisPublisher publisher, LiveSnapshot state, ConcurrentQueue<string> wire, Action<bool> reject)
    {
        var ct = CancellationToken.None;
        var postedAt = new DateTimeOffset(2026, 12, 2, 14, 30, 0, TimeSpan.FromHours(2));
        var original = "  Départ\u2028" + string.Concat(Enumerable.Repeat("🎿", 195)) + "  ";
        var older = new LiveAnnouncement(1, original, postedAt);
        var newer = new LiveAnnouncement(2, "Course open", postedAt);
        var posted = state with { Announcements = [older] };
        var replacement = state with { Announcements = [newer, older] };
        var mark = wire.Count;
        await publisher.PublishAnnouncementAsync(posted, ct);
        var first = Assert.Single(wire.Skip(mark).Select(XDocument.Parse)).Root!.Element("message")!;
        Assert.Equal("2026-12-02T12:30:00.0000000Z", first.Attribute("timestamp")?.Value);
        Assert.Equal("Départ " + string.Concat(Enumerable.Repeat("🎿", 192)) + "…", Assert.Single(first.Elements("text")).Value);
        Assert.Equal(original, Assert.Single(posted.Announcements!).Text);

        await publisher.PublishAnnouncementAsync(replacement, ct);
        await publisher.PublishAnnouncementAsync(replacement with { Version = replacement.Version + 1 }, ct);
        await publisher.PublishAnnouncementAsync(posted, ct);
        await publisher.PublishAnnouncementAsync(state, ct);
        var messages = wire.Skip(mark).Select(XDocument.Parse).ToArray();
        Assert.Equal([first.Value, "Course open", first.Value], messages.Select(d => d.Root!.Element("message")!.Value));
        Assert.Empty(messages.SelectMany(d => d.Descendants("clear")));

        var replayMark = wire.Count;
        await publisher.ClearAndReplayAsync(replacement, ct);
        await publisher.PublishAnnouncementAsync(replacement, ct);
        var replay = wire.Skip(replayMark).Select(XDocument.Parse).ToArray();
        Assert.NotNull(replay[0].Root!.Element("command")?.Element("clear"));
        Assert.Contains(replay.Skip(1).SkipLast(1), d => d.Root!.Element("startlist") is not null);
        Assert.Contains(replay.Skip(1).SkipLast(1), d => d.Root!.Element("command")?.Element("active") is not null);
        Assert.Equal("Course open", replay[^1].Root!.Element("message")?.Element("text")?.Value);

        reject(true);
        await Assert.ThrowsAsync<IOException>(() => publisher.PublishAnnouncementAsync(posted, ct));
        var raceUpdate = SyntheticRace.Update(posted, 5, LiveStatus.Finished, 6123);
        var updateMark = wire.Count;
        await publisher.PublishAsync(raceUpdate, false, ct);
        Assert.Contains(wire.Skip(updateMark).SelectMany(m => XDocument.Parse(m).Descendants("finish")),
            finish => finish.Attribute("bib")?.Value == "5" && finish.Element("time")?.Value == "1:01.23");
        reject(false);
        await publisher.PublishAnnouncementAsync(raceUpdate, ct);
        Assert.Equal(first.Value, XDocument.Parse(wire.Last()).Root!.Element("message")!.Value);
        var exactly200 = new string('x', 199) + "é";
        await publisher.PublishAnnouncementAsync(raceUpdate with { Announcements = [new(3, " " + exactly200 + " ", postedAt)] }, ct);
        Assert.Equal(exactly200, XDocument.Parse(wire.Last()).Root!.Element("message")!.Value);
        var sequences = wire.Skip(mark).Select(m => XmlConvert.ToInt64(XDocument.Parse(m).Root!.Attribute("sequence")!.Value)).ToArray();
        Assert.Equal(Enumerable.Range(0, sequences.Length).Select(i => sequences[0] + i), sequences);
    }
    [Fact]
    public void DefaultSummaryOmitsRacerIdentitiesAndRedactsEchoedPassword()
    {
        const string sent="<livetiming codex=\"9754\" passwd=\"pw-secret\" sequence=\"7\"><startlist runno=\"1\"><racer order=\"1\"><bib>1</bib><lastname>SYNTHETIC</lastname><firstname>Racer</firstname><nat>FIN</nat><fiscode>990001</fiscode></racer></startlist><raceevent><finish bib=\"1\" correction=\"y\"><time>1:00.00</time></finish></raceevent></livetiming>";
        var summary=FisProtocol.Summarize(sent);
        Assert.Equal("sequence=7 startlist run=1 items=1; raceevent[finish#1(correction)]",summary);
        Assert.Equal("sequence=7 error=\"Bad password [REDACTED]\"",FisProtocol.Summarize("<livetiming sequence=\"7\"><error>Bad password pw-secret</error></livetiming>","pw-secret"));
        Assert.Equal("sequence=[REDACTED] startlist run=[REDACTED]; raceevent[dnf#[REDACTED]]",
            FisProtocol.Summarize("<livetiming sequence=\"pw-secret\"><startlist runno=\"pw-secret\"/><raceevent><dnf bib=\"pw-secret\"/></raceevent></livetiming>","pw-secret"));
        var cut=FisProtocol.Summarize($"<livetiming sequence=\"7\"><error>{new string('x',192)}pw-secret</error></livetiming>","pw-secret");
        Assert.DoesNotContain("pw-secr",cut,StringComparison.Ordinal);
        Assert.Equal("[Malformed protocol message omitted]",FisProtocol.Summarize("<livetiming"));
    }
    private static void ValidateProtocol(string[] messages)
    {
        var docs=messages.Select(XDocument.Parse).ToArray();
        Assert.NotNull(docs[0].Root!.Element("raceinfo")); Assert.NotNull(docs[1].Root!.Element("startlist")); Assert.NotNull(docs[2].Root!.Element("command")?.Element("active"));
        Assert.All(docs,d=> { Assert.Equal("9754",d.Root!.Attribute("codex")!.Value); Assert.NotNull(d.Root.Attribute("timestamp")); });
        var events=docs.SelectMany(d=>d.Root!.Elements("raceevent").Elements()).ToArray();
        foreach(var tag in new[]{"start","inter","finish","dns","dnf","dq"}) { Assert.Contains(events,e=>e.Name==tag); }
        Assert.All(events.Where(e=>e.Name=="finish"||e.Name=="inter"),e=> { Assert.NotNull(e.Element("time")); Assert.NotNull(e.Element("diff")); Assert.NotNull(e.Element("rank")); });
        Assert.Equal(docs.Length,docs.Select(d=>d.Root!.Attribute("sequence")!.Value).Distinct().Count());
    }
}
