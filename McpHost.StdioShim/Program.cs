using McpHost.StdioShim;

return await ShimApplication.RunAsync(args, Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.Error);
