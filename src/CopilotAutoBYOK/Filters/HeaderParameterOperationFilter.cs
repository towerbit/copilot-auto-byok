using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
using System.Text.Json.Nodes;

namespace copilot_auto_byok.Filters;

internal sealed class HeaderParameterOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var path = context.ApiDescription.RelativePath ?? string.Empty;

        bool isChatCompletions = path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase);
        bool isResponses = path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase);
        bool isMessages = path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase);
        if (!isChatCompletions && !isResponses && !isMessages) return;

        // 删除保留的头参数：即使填写了值，Swagger UI / OpenAPI 校验器也不会发送它
        if (operation.Parameters != null)
        {
            foreach (var parameter in operation.Parameters
                .Where(p => p.In == ParameterLocation.Header &&
                            string.Equals(p.Name, "Authorization", StringComparison.OrdinalIgnoreCase))
                .ToList())
            {
                operation.Parameters.Remove(parameter);
            }
        }

        AddSecurityRequirement(operation, context, "BearerAuth");
        AddSecurityRequirement(operation, context, "ApiKeyAuth");

        if (isChatCompletions)
        {
            SetRequestBodyExample(operation, """
                {
                  "model": "auto-copilot",
                  "messages": [
                    {
                      "role": "user",
                      "content": "who are you?"
                    }
                  ],
                  "stream": false
                }
                """);
        }

        if (isResponses)
        {
            // $$""" 中单花括号是字面量、{{...}} 才是插值，JSON 的花括号无需转义；
            // 原来写成 $"..." 会被原样放进 raw string，使示例不是合法 JSON。
            SetRequestBodyExample(operation, $$"""
                {
                    "model": "auto-copilot",
                    "instructions": "You are an AI assistant. Today is date: {{DateTime.Today:yyyy-MM-dd}}.",
                    "input": "who are you?",
                    "max_output_tokens": 1024,
                    "stream": false,
                    "reasoning": {
                        "effort": "none"
                    }
                }
                """);
        }

        if (isMessages)
        {
            AddHeaderParameter(operation, "x-api-key", "本服务的 API Key（也可点击 Authorize 用 Bearer 方式填写）");
            SetRequestBodyExample(operation, """
                {
                  "model": "auto-copilot",
                  "max_tokens": 1024,
                  "messages": [
                    {
                      "role": "user",
                      "content": "who are you?"
                    }
                  ],
                  "stream": false
                }
                """);
        }
    }

    private static void SetRequestBodyExample(OpenApiOperation operation, string json)
    {
        if (operation.RequestBody?.Content == null ||
            !operation.RequestBody.Content.TryGetValue("application/json", out var mediaType))
            return;

        // Microsoft.OpenApi 3.x 中 IOpenApiMediaType 接口的 Schema/Example 是只读的，
        // 但具体实现类 OpenApiMediaType 的属性是可写的，转换为具体类型即可赋值。
        if (mediaType is OpenApiMediaType concreteMediaType)
        {
            concreteMediaType.Schema = new OpenApiSchema { Type = JsonSchemaType.Object };
            try
            {
                concreteMediaType.Example = JsonNode.Parse(json);
            }
            catch (System.Text.Json.JsonException)
            {
                // 示例只是文档说明，非法 JSON 时跳过即可，不能让整个 swagger.json 生成失败
            }
        }
    }

    private static void AddSecurityRequirement(OpenApiOperation operation, OperationFilterContext context, string schemeId)
    {
        operation.Security ??= new List<OpenApiSecurityRequirement>();

        var reference = new OpenApiSecuritySchemeReference(schemeId, context.Document, null);
        var requirement = new OpenApiSecurityRequirement();
        requirement[reference] = new List<string>();
        operation.Security.Add(requirement);
    }

    private static void AddHeaderParameter(OpenApiOperation operation, string name, string description)
    {
        if (operation == null || operation.Parameters == null) return;

        if (operation.Parameters.Any(p =>
                string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) &&
                p.In == ParameterLocation.Header))
            return;

        operation.Parameters.Add(new OpenApiParameter
        {
            Name = name,
            In = ParameterLocation.Header,
            Description = description,
            Required = false,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        });
    }
}
