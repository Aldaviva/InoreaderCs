using InoreaderCs.Auth;
using System.Net;
using System.Net.Mime;
using System.Text;
using Unfucked.HTTP.Exceptions;

namespace Tests.Auth;

public class PasswordAuthClientTest: IDisposable {

    private readonly PasswordAuthParameters _password    = new("user@aldaviva.com", "abc123", 456, "789");
    private readonly IAuthTokenPersister    _persister   = A.Fake<IAuthTokenPersister>();
    private readonly IUnfuckedHttpHandler   _httpHandler = A.Fake<UnfuckedHttpHandler>(options => options.CallsBaseMethods());
    private readonly IHttpClient            _http;
    private readonly PasswordAuthClient     _auth;

    public PasswordAuthClientTest() {
        _http = UnfuckedHttpClient.Create(_httpHandler);
        _auth = new PasswordAuthClient(_password, _persister, _http);
    }

    [Fact]
    public async Task Hit() {
        A.CallTo(() => _persister.LoadAuthTokens()).Returns(new PersistedAuthTokens { PasswordAuthToken = "qwerty" });

        IUserAuthToken actual = await _auth.FetchValidUserToken();
        actual.AuthenticationHeaderValue.Scheme.Should().Be("GoogleLogin");
        actual.AuthenticationHeaderValue.Parameter.Should().Be("auth=qwerty");
        actual.RequestHeaders.Should().HaveCount(2).And.Contain(new Dictionary<string, object> {
            { "AppId", 456 },
            { "AppKey", "789" }
        });
    }

    [Fact]
    public async Task Miss() {
        A.CallTo(() => _persister.LoadAuthTokens()).Returns<PersistedAuthTokens?>(null);

        string? actualRequestBody = null;
        A.CallTo(() => _httpHandler.TestableSendAsync(
                An<HttpRequestMessage>.That.Matches(req => req.Method == HttpMethod.Post && req.RequestUri == new Uri("https://www.inoreader.com/accounts/ClientLogin")), A<CancellationToken>._))
            .Invokes((HttpRequestMessage req, CancellationToken _) => { actualRequestBody = req.Content.ReadAsString(); })
            .Returns(new HttpResponseMessage {
                Content = new StringContent(
                    """
                    SID=null
                    LSID=null
                    Auth=asdf
                    Username=user
                    Email=user@aldaviva.com
                    Picture=https://www.inoreader.com/cdn/profile_picture/1006195123/5ytcddmU6y6x?s=128
                    NewUser=0
                    """,
                    Encoding.UTF8, MediaTypeNames.Text.Html)
            });

        IUserAuthToken actual = await _auth.FetchValidUserToken();
        actual.AuthenticationHeaderValue.Scheme.Should().Be("GoogleLogin");
        actual.AuthenticationHeaderValue.Parameter.Should().Be("auth=asdf");
        actual.RequestHeaders.Should().HaveCount(2).And.Contain(new Dictionary<string, object> {
            { "AppId", 456 },
            { "AppKey", "789" }
        });

        A.CallTo(() => _httpHandler.TestableSendAsync(An<HttpRequestMessage>.That.Matches(req =>
            req.Method == HttpMethod.Post &&
            req.RequestUri == new Uri("https://www.inoreader.com/accounts/ClientLogin") &&
            req.Headers.UserAgent.ToString() == "Inoreader Android v7.10.8" &&
            req.Content!.Headers.ContentLanguage.Single() == "en_US"), A<CancellationToken>._)).MustHaveHappened();
        actualRequestBody.Should().Be("Email=user%40aldaviva.com&Passwd=abc123&AppId=456&AppKey=789");
        A.CallTo(() => _persister.SaveAuthTokens(A<PersistedAuthTokens>.That.Matches(match => match.PasswordAuthToken == "asdf"))).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task WrongCredentials() {
        A.CallTo(() => _persister.LoadAuthTokens()).Returns<PersistedAuthTokens?>(null);

        A.CallTo(() => _httpHandler.TestableSendAsync(An<HttpRequestMessage>.That.Matches(req =>
            req.Method == HttpMethod.Post &&
            req.RequestUri == new Uri("https://www.inoreader.com/accounts/ClientLogin")
        ), A<CancellationToken>._)).Returns(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        Func<Task<IUserAuthToken>> thrower = () => _auth.FetchValidUserToken();
        await thrower.Should().ThrowAsync<InoreaderException.Unauthorized>().WithMessage("Failed to create password auth token: 401")
            .WithInnerException<InoreaderException.Unauthorized, NotAuthorizedException>();
    }

    [Fact]
    public async Task RecreateOnExpired() {
        A.CallTo(() => _persister.LoadAuthTokens()).Returns(new PersistedAuthTokens { PasswordAuthToken = "oldToken" });

        A.CallTo(() => _httpHandler.TestableSendAsync(
                An<HttpRequestMessage>.That.Matches(req => req.Method == HttpMethod.Post && req.RequestUri == new Uri("https://www.inoreader.com/accounts/ClientLogin")), A<CancellationToken>._))
            .Returns(new HttpResponseMessage {
                Content = new StringContent(
                    """
                    SID=null
                    LSID=null
                    Auth=newToken
                    """,
                    Encoding.UTF8, MediaTypeNames.Text.Html)
            });

        IUserAuthToken actual = await _auth.FetchValidUserToken(true);

        actual.AuthenticationHeaderValue.Scheme.Should().Be("GoogleLogin");
        actual.AuthenticationHeaderValue.Parameter.Should().Be("auth=newToken");
    }

    [Fact]
    public async Task ProcessingException() {
        A.CallTo(() => _persister.LoadAuthTokens()).Returns<PersistedAuthTokens?>(null);

        A.CallTo(() => _httpHandler.TestableSendAsync(An<HttpRequestMessage>.That.Matches(req =>
            req.Method == HttpMethod.Post &&
            req.RequestUri == new Uri("https://www.inoreader.com/accounts/ClientLogin")
        ), A<CancellationToken>._)).Throws((HttpRequestMessage req, CancellationToken _) => new ProcessingException(new IOException("test error"), HttpExceptionParams.FromRequest(req)));

        await _auth.Invoking(a => a.FetchValidUserToken()).Should().ThrowAsync<ProcessingException>();
    }

    [Fact]
    public void OverrideHttpClient() {
        PasswordAuthClient auth = new(_password, _persister);

        UnfuckedHttpClient httpClientToDispose   = (UnfuckedHttpClient) auth.HttpClient;
        long               oldResponseBufferSize = httpClientToDispose.MaxResponseContentBufferSize;

        auth.HttpClient = _http;

        var thrower = () => httpClientToDispose.MaxResponseContentBufferSize = oldResponseBufferSize - 1;
        thrower.Should().Throw<ObjectDisposedException>();

        auth.Dispose();
    }

    [Fact]
    public void DefaultToHttpClientFrom() {
        PasswordAuthClient       auth = new(_password, _persister);
        using UnfuckedHttpClient http = new();

        using InoreaderClient inoreader = new(new InoreaderOptions {
            AuthClient = auth,
            HttpClient = http
        });

        auth.HttpClient.Should().BeSameAs(http);
    }

    [Fact]
    public void DisposeSemaphoreOnlyWhenOverridden() {
        SemaphoreSlim      synchronizer = new(1);
        PasswordAuthClient authClient   = new(_password, _persister) { Synchronizer = synchronizer };
        authClient.Dispose();
        synchronizer.Invoking(s => s.Wait()).Should().NotThrow<ObjectDisposedException>("semaphore should not have been disposed since the auth client didn't construct it");
        synchronizer.Dispose();

        authClient   = new PasswordAuthClient(_password, _persister);
        synchronizer = authClient.Synchronizer;
        authClient.Dispose();
        synchronizer.Invoking(s => s.Wait()).Should().Throw<ObjectDisposedException>("semaphore should have been disposed since the auth client constructed it");
    }

    public void Dispose() {
        _auth.Dispose();
        _http.Dispose();
        GC.SuppressFinalize(this);
    }

}