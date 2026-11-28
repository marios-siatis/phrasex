using Amazon.S3;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Moq;
using PhraseX.Api;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

public class RenderingTests
{
    private class Photo(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }

    [Fact]
    public async Task PackagedFontAndLogoProducePortraitJpeg()
    {
        var dir = Directory.CreateTempSubdirectory("phrasex-render-");
        try
        {
            using var source = new Image<Rgba32>(80,80,Color.White);
            using var bytes = new MemoryStream();
            source.SaveAsJpeg(bytes);
            using var http = new HttpClient(new Photo(bytes.ToArray()));
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
                ["Storage:LocalPath"] = dir.FullName }).Build();
            var env = new Mock<IWebHostEnvironment>();
            env.SetupGet(e => e.ContentRootPath).Returns(AppContext.BaseDirectory);
            var renderer = new ImageComposer(http, config, Mock.Of<IAmazonS3>(), env.Object);
            var url = await renderer.ComposeAndStore("https://images.pexels.com/fixture.jpg", "A test quote", "phrasex.png", "Author", default);
            using var output = Image.Load<Rgb24>(Path.Combine(dir.FullName, Path.GetFileName(url)));
            Assert.Equal(1080, output.Width);
            Assert.Equal(1350, output.Height);
            Assert.Contains(Enumerable.Range(1110,180), y => Enumerable.Range(410,260).Any(x => output[x,y] != output[0,0]));
        }
        finally { dir.Delete(true); }
    }
}
