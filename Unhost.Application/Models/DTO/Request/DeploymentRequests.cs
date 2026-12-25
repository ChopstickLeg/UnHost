namespace Unhost.Application.Models.DTO.Request;

public sealed record RedeployDeploymentRequest(bool KeepCurrentSecrets = false);
