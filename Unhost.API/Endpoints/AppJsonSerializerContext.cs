using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;
using Unhost.Docker.Models;

namespace Unhost.API.Endpoints;

[JsonSerializable(typeof(WhoAmIResponse))]
[JsonSerializable(typeof(SetupRequest))]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(IEnumerable<IdentityError>))]
[JsonSerializable(typeof(StatusResponse))]
[JsonSerializable(typeof(InitializeLocalSwarmRequest))]
[JsonSerializable(typeof(LocalClusterResponse))]
[JsonSerializable(typeof(ClusterJoinCommandsResponse))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
[JsonSerializable(typeof(CreateServiceRequest))]
[JsonSerializable(typeof(CreateServiceResponse))]
[JsonSerializable(typeof(DockerServiceSpec))]
[JsonSerializable(typeof(UpdateServiceResponse))]
[JsonSerializable(typeof(UpdateEnvironmentRequest))]
[JsonSerializable(typeof(CreateApplicationSecretRequest))]
[JsonSerializable(typeof(RotateApplicationSecretRequest))]
[JsonSerializable(typeof(ApplicationSecretResponse))]
[JsonSerializable(typeof(ApplicationSecretMutationResponse))]
[JsonSerializable(typeof(ApplicationSettingsResponse))]
[JsonSerializable(typeof(EnvironmentVariableInput))]
[JsonSerializable(typeof(EnvironmentVariableResponse))]
[JsonSerializable(typeof(InitialSecretInput))]
[JsonSerializable(typeof(ServiceListItemResponse[]))]
[JsonSerializable(typeof(ScaleApplicationRequest))]
[JsonSerializable(typeof(ServiceListItemResponse))]
[JsonSerializable(typeof(DockerLogEntry))]
[JsonSerializable(typeof(AddRouteRequest))]
[JsonSerializable(typeof(IngressStatusResponse))]
[JsonSerializable(typeof(CreateAgentTokenRequest))]
[JsonSerializable(typeof(AgentJoinTokenResponse))]
[JsonSerializable(typeof(AgentSummaryResponse[]))]
[JsonSerializable(typeof(AgentPingResponse))]
[JsonSerializable(typeof(RemoteSwarmSetupResponse))]
[JsonSerializable(typeof(CreateRegistryCredentialRequest))]
[JsonSerializable(typeof(UpdateRegistryCredentialRequest))]
[JsonSerializable(typeof(RegistryCredentialResponse))]
[JsonSerializable(typeof(RegistryCredentialResponse[]))]
[JsonSerializable(typeof(RegistryValidationResponse))]
internal partial class AppJsonSerializerContext : JsonSerializerContext;
