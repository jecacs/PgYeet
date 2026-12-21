using BenchmarkDotNet.Running;
using Bench;

// Run in Release against the Docker Postgres: dotnet run -c Release --project Bench -- --filter '*'
BenchmarkSwitcher.FromAssembly(typeof(InsertBenchmark).Assembly)
    .Run(args.Length == 0 ? ["--filter", "*"] : args);
