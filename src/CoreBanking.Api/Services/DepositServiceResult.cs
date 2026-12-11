namespace CoreBanking.Api.Services;

public sealed record DepositServiceResult(
    int StatusCode,
    string ResponseBody,
    bool IsReplay);
