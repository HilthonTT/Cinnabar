using Cinnabar.Client;
using Cinnabar.Samples.WebApi.DTOs;

namespace Cinnabar.Samples.WebApi.Middleware;

public sealed class RedisExceptionHandler(ILogger<RedisExceptionHandler> logger) : IMiddleware
{
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (RedisException ex)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(
                RedisResponse<object>.Fail(ex.Message));
        }
        catch (RedisConnectionException ex)
        {
            // The message names internal hosts and socket errors: log it, don't return it.
            logger.LogError(ex, "Redis connection failed.");
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(
                RedisResponse<object>.Fail("The data store is unavailable."));
        }
    }
}
