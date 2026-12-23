var builder = DistributedApplication.CreateBuilder(args);

builder.AddDotnetProject("server", "../QuestMaster.Server/QuestMaster.Server.csproj")
    .WithHttpHealthCheck("/health");

builder.Build().Run();
