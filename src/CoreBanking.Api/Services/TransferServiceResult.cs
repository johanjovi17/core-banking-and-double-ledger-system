namespace CoreBanking.Api.Services;

public sealed record TransferServiceResult(
    int StatusCode,
    string ResponseBody,
    bool IsReplay);
