using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace LegacyAI.Tests;

// Exercises the real ASP.NET pipeline without sockets or an external test-server package.
public sealed class InProcessServer : HttpMessageHandler, IServer
{
    private Func<HttpRequestMessage, Task<HttpResponseMessage>>? _process;
    public IFeatureCollection Features { get; } = new FeatureCollection();
    public InProcessServer() => Features.Set<IServerAddressesFeature>(new ServerAddressesFeature());
    public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull
    {
        _process = async request =>
        {
            var headers = new HeaderDictionary();
            foreach (var header in request.Headers) headers[header.Key] = new StringValues(header.Value.ToArray());
            headers["Host"] = request.Headers.Host ?? request.RequestUri!.Authority;
            if (request.Content is not null)
                foreach (var header in request.Content.Headers) headers[header.Key] = new StringValues(header.Value.ToArray());
            var bytes = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            headers.ContentLength = bytes.LongLength;
            await using var input = new MemoryStream(bytes);
            await using var output = new MemoryStream();
            var response = new HttpResponseFeature();
            var features = new FeatureCollection();
            features.Set<IHttpRequestFeature>(new HttpRequestFeature
            {
                Method = request.Method.Method, Scheme = request.RequestUri!.Scheme,
                Path = request.RequestUri.AbsolutePath, QueryString = request.RequestUri.Query,
                Protocol = "HTTP/1.1", Headers = headers, Body = input
            });
            features.Set<IHttpResponseFeature>(response);
            features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(bytes.Length > 0));
            features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(output));
            var context = application.CreateContext(features);
            Exception? error = null;
            try
            {
                await application.ProcessRequestAsync(context);
                var result = new HttpResponseMessage((HttpStatusCode)response.StatusCode) { Content = new ByteArrayContent(output.ToArray()) };
                foreach (var header in response.Headers)
                    if (!result.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                        result.Content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
                return result;
            }
            catch (Exception ex) { error = ex; throw; }
            finally { application.DisposeContext(context, error); }
        };
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        (_process ?? throw new InvalidOperationException("Server has not started."))(request);

    private sealed class BodyDetection(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => canHaveBody;
    }
}
