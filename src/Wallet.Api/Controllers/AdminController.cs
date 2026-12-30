using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wallet.Api.Auth;
using Wallet.Api.Contracts;
using Wallet.Core.Abstractions;
using Wallet.Core.Errors;
using Wallet.Core.Models;
using Wallet.Core.Security;

namespace Wallet.Api.Controllers;

[ApiController]
[Route("admin")]
[Authorize(Policy = WalletClaims.AdminPolicy)]
public sealed class AdminController : ControllerBase
{
    private readonly IApiKeyRepository _keys;
    private readonly ILogger<AdminController> _logger;

    public AdminController(IApiKeyRepository keys, ILogger<AdminController> logger)
    {
        _keys = keys;
        _logger = logger;
    }

    /// <summary>Creates an API client.</summary>
    [HttpPost("clients")]
    public async Task<ActionResult<ClientResponse>> CreateClient(
        CreateClientRequest request,
        CancellationToken cancellationToken)
    {
        ClientRole role;
        switch (request.Role)
        {
            case WalletClaims.StoreRole:
                role = ClientRole.Store;
                break;
            case WalletClaims.AdminRole:
                role = ClientRole.Admin;
                break;
            default:
                ModelState.AddModelError(nameof(request.Role), $"Role must be '{WalletClaims.StoreRole}' or '{WalletClaims.AdminRole}'.");
                return ValidationProblem(ModelState);
        }

        try
        {
            var client = await _keys.CreateClientAsync(request.Name, role, cancellationToken);
            return Created($"/admin/clients/{client.PublicId}", ToResponse(client));
        }
        catch (DuplicateClientNameException)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "A client with this name already exists");
        }
    }

    /// <summary>Lists all API clients.</summary>
    [HttpGet("clients")]
    public async Task<ActionResult<IReadOnlyList<ClientResponse>>> ListClients(CancellationToken cancellationToken)
    {
        var clients = await _keys.ListClientsAsync(cancellationToken);
        return Ok(clients.Select(ToResponse).ToList());
    }

    /// <summary>Issues a key for a client. The response holds the raw key and it is shown only once.</summary>
    [HttpPost("clients/{clientId:guid}/keys")]
    public async Task<ActionResult<IssuedApiKeyResponse>> IssueKey(Guid clientId, CancellationToken cancellationToken)
    {
        try
        {
            var issued = await _keys.IssueKeyAsync(clientId, cancellationToken);
            _logger.LogInformation(
                "Admin client {AdminClientId} issued key {KeyId} for client {ClientId}",
                User.FindFirst(WalletClaims.ClientPublicId)?.Value, issued.Info.KeyId, clientId);
            return Created(
                $"/admin/clients/{clientId}/keys",
                new IssuedApiKeyResponse(issued.Info.KeyId, issued.Info.CreatedAtUtc, issued.RawKey));
        }
        catch (ClientNotFoundException)
        {
            return ClientNotFound();
        }
    }

    /// <summary>Lists the keys of a client. Never the raw key or the hash.</summary>
    [HttpGet("clients/{clientId:guid}/keys")]
    public async Task<ActionResult<IReadOnlyList<ApiKeyResponse>>> ListKeys(Guid clientId, CancellationToken cancellationToken)
    {
        try
        {
            var keys = await _keys.ListKeysAsync(clientId, cancellationToken);
            return Ok(keys.Select(k => new ApiKeyResponse(k.KeyId, k.CreatedAtUtc, k.RevokedAtUtc)).ToList());
        }
        catch (ClientNotFoundException)
        {
            return ClientNotFound();
        }
    }

    /// <summary>Revokes a key. Revoking a key that is already revoked still succeeds.</summary>
    [HttpDelete("keys/{keyId:guid}")]
    public async Task<IActionResult> RevokeKey(Guid keyId, CancellationToken cancellationToken)
    {
        try
        {
            await _keys.RevokeKeyAsync(keyId, cancellationToken);
            _logger.LogInformation(
                "Admin client {AdminClientId} revoked key {KeyId}",
                User.FindFirst(WalletClaims.ClientPublicId)?.Value, keyId);
            return NoContent();
        }
        catch (ApiKeyNotFoundException)
        {
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "Key not found");
        }
    }

    private ObjectResult ClientNotFound() =>
        Problem(statusCode: StatusCodes.Status404NotFound, title: "Client not found");

    private static ClientResponse ToResponse(ApiClient client) =>
        new(client.PublicId, client.Name, client.Role == ClientRole.Admin ? WalletClaims.AdminRole : WalletClaims.StoreRole, client.CreatedAtUtc);
}
