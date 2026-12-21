using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Soenneker.Dtos.HttpClientOptions;
using Soenneker.Extensions.Configuration;
using Soenneker.Hashing.XxHash;
using Soenneker.Make.HttpClients.Abstract;
using Soenneker.Utils.HttpClientCache.Abstract;

namespace Soenneker.Make.HttpClients;

/// <inheritdoc cref="IMakeOpenApiHttpClient" />
public sealed class MakeOpenApiHttpClient : IMakeOpenApiHttpClient
{
    private readonly IHttpClientCache _httpClientCache;
    private readonly IConfiguration _configuration;
    private readonly string _baseUrl;
    private volatile Uri? _configuredUri;
    private readonly string _authHeaderName;
    private const string _defaultTemplate = "Bearer {token}";
    private readonly string? _authHeaderValueTemplate;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private readonly ConditionalWeakTable<string, ClientLookup> _lookups = new();
    private readonly ConcurrentDictionary<string, byte> _clientIds = new(concurrencyLevel: 4, capacity: 7);

    private const string _prodBaseUrl = "https://us1.make.com/api/v2";

    public MakeOpenApiHttpClient(IHttpClientCache httpClientCache, IConfiguration config)
    {
        _httpClientCache = httpClientCache;
        _configuration = config;
        _baseUrl = config["Make:ClientBaseUrl"] ?? _prodBaseUrl;
        _authHeaderName = config["Make:AuthHeaderName"] ?? "Authorization";
        _authHeaderValueTemplate = config["Make:AuthHeaderValueTemplate"];
    }

    public ValueTask<HttpClient> Get(CancellationToken cancellationToken = default)
    {
        return Get(_configuration.GetStringStrict("Make:ApiKey"), _baseUrl, cancellationToken);
    }

    public ValueTask<HttpClient> Get(string apiKey, CancellationToken cancellationToken = default)
    {
        return Get(apiKey, _baseUrl, cancellationToken);
    }

    public ValueTask<HttpClient> Get(string apiKey, string baseUrl, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);

        if (!_lookups.TryGetValue(apiKey, out ClientLookup? lookup) || !string.Equals(lookup.BaseUrl, baseUrl, StringComparison.Ordinal))
        {
            Uri baseUri = baseUrl == _baseUrl
                ? _configuredUri ??= new Uri(baseUrl, UriKind.Absolute)
                : new Uri(baseUrl, UriKind.Absolute);
            string id = GetClientId(apiKey, baseUri);
            _clientIds.TryAdd(id, 0);
            lookup = new ClientLookup(baseUrl, baseUri, id);
            _lookups.AddOrUpdate(apiKey, lookup);
        }

        return _httpClientCache.Get(lookup.Id,
            (apiKey, baseUri: lookup.BaseUri, provider: this), static state =>
            {
                string authHeaderValue = state.provider._authHeaderValueTemplate is null
                    ? "Bearer " + state.apiKey
                    : state.provider._authHeaderValueTemplate.Replace("{token}", state.apiKey, StringComparison.Ordinal);

                return new HttpClientOptions
                {
                    BaseAddress = state.baseUri,
                    DefaultRequestHeaders = new Dictionary<string, string>
                    {
                        {state.provider._authHeaderName, authHeaderValue},
                    }
                };
            }, cancellationToken);
    }

    private string GetClientId(string apiKey, Uri baseUri)
    {
        string value = $"{apiKey}\0{baseUri}\0{_authHeaderName}\0{_authHeaderValueTemplate ?? _defaultTemplate}";

        return $"{nameof(MakeOpenApiHttpClient)}:{_instanceId}:{XxHash3Util.Hash(value)}";
    }

    public void Dispose()
    {
        foreach (string clientId in _clientIds.Keys)
        {
            _httpClientCache.RemoveSync(clientId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (string clientId in _clientIds.Keys)
        {
            await _httpClientCache.Remove(clientId);
        }
    }
}
