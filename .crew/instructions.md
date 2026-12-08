# Crew worker notes for this machine

- The sandbox has no network: restore from the local NuGet cache and build into an isolated
  output directory, because the default `obj\...\intermediatexaml\Gauge.dll` path fails with
  CS2012 (access denied) and WMC9999 inside the sandbox:

  ```powershell
  dotnet test --project Gauge.Tests/Gauge.Tests.csproj --artifacts-path obj/crew-check -p:UseSharedCompilation=false -p:RestoreSources="C:\Users\WellCalm\.nuget\packages"
  ```

- Swift tests (mac/) cannot run on this Windows machine; keep Swift changes a line-for-line
  mirror of the C# change and say so in the report.
