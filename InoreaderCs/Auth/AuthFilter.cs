using System.Net;
using System.Net.Http.Headers;
using Unfucked.HTTP.Exceptions;
using Unfucked.HTTP.Filters;

namespace InoreaderCs.Auth;

internal sealed class AuthFilter(IAuthClient authClient): ClientRequestFilter, ClientResponseFilter {

    /// <exception cref="ProcessingException"></exception>
    /// <exception cref="InoreaderException.Unauthorized"></exception>
    public async ValueTask<HttpRequestMessage> Filter(HttpRequestMessage request, FilterContext context, CancellationToken cancellationToken) {
        HttpRequestHeaders headers = request.Headers;
        if (request.RequestUri!.BelongsToDomain(InoreaderClient.ApiRoot) && headers.Authorization == null) {
            try {
                IUserAuthToken userAuthToken = await authClient.FetchValidUserToken().ConfigureAwait(false);

                headers.Authorization = userAuthToken.AuthenticationHeaderValue;

                foreach (KeyValuePair<string, object> header in userAuthToken.RequestHeaders?.AsEnumerable() ?? []) {
                    headers.Add(header.Key, header.Value.ToString());
                }
            } catch (FormatException e) {
                throw new ProcessingException(e, HttpExceptionParams.FromRequest(request));
            }
        }
        return request;
    }

    public async ValueTask<HttpResponseMessage> Filter(HttpResponseMessage response, FilterContext context, CancellationToken cancellationToken) {
        if (response is { StatusCode: HttpStatusCode.Unauthorized, RequestMessage: {} failedRequest } &&
            failedRequest.RequestUri!.BelongsToDomain(InoreaderClient.ApiRoot) &&
            failedRequest.Headers.Authorization.Scheme == "GoogleLogin" &&
            failedRequest.Properties.GetValueOrNull("replayed") is not true) {

            await authClient.FetchValidUserToken(true).ConfigureAwait(false); // invalidate auth token cache, so the request filter will be forced to use a fresh value

            HttpRequestMessage replayedRequest = new(failedRequest.Method, failedRequest.RequestUri) {
                Version = failedRequest.Version,
                Content = failedRequest.Content // this may need to be buffered or cloned and rewound or something
            };
            await (failedRequest.Content?.LoadIntoBufferAsync()).OrComplete().ConfigureAwait(false);
            replayedRequest.Properties.AddAll(failedRequest.Properties);
            replayedRequest.Properties["replayed"] = true;
            foreach (KeyValuePair<string, IEnumerable<string>> failedRequestHeader in failedRequest.Headers) {
                replayedRequest.Headers.Add(failedRequestHeader.Key, failedRequestHeader.Value);
            }
            replayedRequest.Headers.Authorization = null;

            return await context.Handler.FilterAndSendAsync(replayedRequest, cancellationToken).ConfigureAwait(false);
        } else {
            return response;
        }
    }

}