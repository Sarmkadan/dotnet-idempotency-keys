using Microsoft.AspNetCore.Mvc;

namespace DotnetIdempotencyKeys.TestApp;

/// <summary>MVC controller used to verify the attribute on actions.</summary>
[ApiController]
[Route("payments")]
public sealed class PaymentsController(SideEffects effects) : ControllerBase
{
    /// <summary>Creates a payment.</summary>
    [HttpPost]
    [Idempotent(RequireKey = true)]
    public IActionResult Create([FromBody] PaymentRequest request)
    {
        var n = effects.Increment("payments");
        return StatusCode(201, new { id = n, request.Amount });
    }
}

/// <summary>Payment request body.</summary>
public sealed record PaymentRequest(decimal Amount);
