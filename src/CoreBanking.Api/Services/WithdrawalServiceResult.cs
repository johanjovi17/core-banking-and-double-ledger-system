namespace CoreBanking.Api.Services;

public sealed record WithdrawalServiceResult(
    int StatusCode,
    string ResponseBody,
    bool IsReplay);
