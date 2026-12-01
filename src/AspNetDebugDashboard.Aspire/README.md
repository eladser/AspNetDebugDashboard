# AspNetDebugDashboard.Aspire

Adds a "Debug dashboard" link to a service in the .NET Aspire dashboard, so you get to the [AspNetDebugDashboard](https://github.com/eladser/AspNetDebugDashboard) page in one click.

![Debug dashboard](https://raw.githubusercontent.com/eladser/AspNetDebugDashboard/main/docs/images/overview.png)

## Use

Add the package to the AppHost project, not the service:

```bash
dotnet add package AspNetDebugDashboard.Aspire
```

```csharp
builder.AddProject<Projects.Api>("api").WithDebugDashboard();
builder.AddProject<Projects.Other>("other").WithDebugDashboard("/dev/debug");
```

The link goes to `/_debug` on the https endpoint if the service has one, otherwise http. It shows in the resource table and the resource details.

The service itself still needs `AddDebugDashboard()` and `UseDebugDashboard()`. Without this package the dashboard's address is already logged at startup, and Aspire's console log view shows it as a link.

Needs .NET 10 and Aspire 17.

## License

MIT.
