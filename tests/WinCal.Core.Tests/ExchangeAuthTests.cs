using System.Net;
using Microsoft.Exchange.WebServices.Data;
using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

/// <summary>
/// Распознавание отказа входа. Промах здесь не виден глазами, зато дорог:
/// нераспознанный отказ повторяется каждую минуту и блокирует доменную учётку.
/// </summary>
public class ExchangeAuthTests
{
    /// <summary>Так приходит 401 от сервера: внутреннее исключение библиотеки внутри ServiceRequestException.</summary>
    private static Exception LibraryFailure(HttpStatusCode status)
    {
        var type = typeof(ExchangeService).Assembly
            .GetType("Microsoft.Exchange.WebServices.Data.EwsHttpClientException", throwOnError: true)!;
        var inner = (Exception)Activator.CreateInstance(type, new HttpResponseMessage(status))!;
        return new ServiceRequestException("The request failed. " + inner.Message, inner);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public void Server_refusal_counts_as_auth_failure(HttpStatusCode status) =>
        Assert.True(ExchangeSource.IsAuthFailure(LibraryFailure(status)));

    [Fact]
    public void Server_error_is_not_auth_failure() =>
        Assert.False(ExchangeSource.IsAuthFailure(LibraryFailure(HttpStatusCode.InternalServerError)));
}
