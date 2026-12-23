using InoreaderCs.Auth;
using System.Net;
using System.Net.Http.Headers;
using Unfucked.HTTP.Exceptions;
using Unfucked.HTTP.Filters;

namespace Tests.Auth;

public class AuthFilterTest {

    private readonly IAuthClient _authClient = A.Fake<IAuthClient>();
    private readonly AuthFilter  _filter;
    // private readonly AuthResponseFilter responseFilter;

    public AuthFilterTest() {
        _filter = new AuthFilter(_authClient);
        // responseFilter = new AuthResponseFilter(_authClient);
    }

    [Fact]
    public async Task ModifiesRequest() {
        A.CallTo(() => _authClient.FetchValidUserToken()).Returns(new UserPasswordToken("abc", 123, "def"));

        using HttpRequestMessage req = new(HttpMethod.Get, "https://www.inoreader.com/reader/api/0/user-info");

        using HttpRequestMessage filteredRequest = await _filter.Filter(req, new FilterContext(), CancellationToken.None);

        filteredRequest.Should().BeSameAs(req);
        filteredRequest.Headers.Authorization!.Scheme.Should().Be("GoogleLogin");
        filteredRequest.Headers.Authorization.Parameter.Should().Be("auth=abc");
        filteredRequest.Headers.GetValues("AppId").Should().ContainSingle().And.Contain("123");
        filteredRequest.Headers.GetValues("AppKey").Should().ContainSingle().And.Contain("def");
    }

    [Theory]
    [InlineData("https://www.inoreader.com.evilsite.com/reader/api/0/user-info")]
    [InlineData("https://evilsite.com/https://www.inoreader.com/reader/api/0/user-info")]
    public async Task SiteLock(string url) {
        A.CallTo(() => _authClient.FetchValidUserToken()).Returns(new UserPasswordToken("abc", 123, "def"));

        using HttpRequestMessage req = new(HttpMethod.Get, url);

        using HttpRequestMessage filteredRequest = await _filter.Filter(req, new FilterContext(), CancellationToken.None);

        filteredRequest.Headers.Authorization.Should().BeNull("wrong domain");
        filteredRequest.Headers.Should().NotContainKeys("AppId", "AppKey");
    }

    [Fact]
    public async Task Errors() {
        A.CallTo(() => _authClient.FetchValidUserToken()).Returns(new MalformedAuthToken());

        using HttpRequestMessage req = new(HttpMethod.Get, "https://www.inoreader.com/reader/api/0/user-info");

        await _filter.Invoking(async f => await f.Filter(req, new FilterContext(), CancellationToken.None)).Should().ThrowAsync<ProcessingException>();
    }

    private sealed class MalformedAuthToken: IUserAuthToken {

        public AuthenticationHeaderValue AuthenticationHeaderValue => new("Bearer", "abc");

        public IDictionary<string, object>? RequestHeaders { get; } = new Dictionary<string, object> {
            ["invalid header name with spaces"] = "header value"
        };

    }

    [Fact]
    public async Task ReplayOnUnauthorized() {
        IUnfuckedHttpHandler     httpHandler = A.Fake<UnfuckedHttpHandler>(options => options.CallsBaseMethods());
        using UnfuckedHttpClient httpClient  = UnfuckedHttpClient.Create(httpHandler);
        httpClient.Register((ClientRequestFilter) _filter, 0);
        httpClient.Register((ClientResponseFilter) _filter, 0);

        string userToken = "oldToken";
        A.CallTo(() => _authClient.FetchValidUserToken(A<bool>._))
            .Invokes((bool force) => {
                if (force) {
                    userToken = "newToken";
                }
            })
            .ReturnsLazily(() => new UserPasswordToken(userToken, 123, "def"));

        A.CallTo(() => httpHandler.TestableSendAsync(
                An<HttpRequestMessage>.That.Matches(req => req.RequestUri == new Uri("https://www.inoreader.com/reader/api/0/testMethod")), A<CancellationToken>._))
            .ReturnsLazily((HttpRequestMessage req, CancellationToken ct) =>
                new HttpResponseMessage(req.Headers.Authorization?.Parameter == "auth=newToken" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized) { RequestMessage = req });

        using HttpResponseMessage actual = await httpClient.Target("https://www.inoreader.com/reader/api/0/testMethod").Get(TestContext.Current.CancellationToken);

        actual.StatusCode.Should().Be(HttpStatusCode.OK);

    }

}