using Hookline.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Hookline.Api.Http;

/// <summary>Builds the response envelope, so every route answers in the same shape.</summary>
internal static class Envelope
{
    public static Ok<ApiResponse<T>> Ok<T>(T data, PageMeta? meta = null) =>
        TypedResults.Ok(new ApiResponse<T>(true, data, Meta: meta));

    public static Created<ApiResponse<T>> Created<T>(string location, T data) =>
        TypedResults.Created(location, new ApiResponse<T>(true, data));

    public static Accepted<ApiResponse<T>> Accepted<T>(string location, T data) =>
        TypedResults.Accepted(location, new ApiResponse<T>(true, data));

    public static JsonHttpResult<ApiResponse<object>> Fail(
        int statusCode, string error, IReadOnlyDictionary<string, string[]>? details = null) =>
        TypedResults.Json(new ApiResponse<object>(false, Error: error, Details: details), statusCode: statusCode);

    public static JsonHttpResult<ApiResponse<object>> NotFound(string what) =>
        Fail(StatusCodes.Status404NotFound, $"{what} not found.");

    public static JsonHttpResult<ApiResponse<object>> Invalid(IReadOnlyDictionary<string, string[]> details) =>
        Fail(StatusCodes.Status400BadRequest, "The request is not valid.", details);
}
