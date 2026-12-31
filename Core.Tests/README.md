# Core.Tests Directory README

## Overview
This project contains unit tests for the SE2SaveEditor.Core library. It uses xUnit as the test framework and FluentAssertions for assertions.

## Structure
```
Core.Tests/
├── Core.Tests.csproj          # Project file with test framework references
└── UnitTests/
    ├── PcuTableTests.cs       # Tests for PCU table validation logic (PASSING)
    └── SaveEngineTests.cs     # Tests for SaveEngine functionality (work in progress)
```

## Test Coverage Goals
- **PCU Table**: 100% coverage of static methods
- **SaveEngine**: Target methods like `SumGridPcu`, `IsPlayerOwner` need integration tests
- **CI Integration**: All tests run on every commit via pre-commit hooks

## Running Tests Locally
```powershell
# Restore dependencies (one-time)
dotnet restore Core.Tests/Core.Tests.csproj

# Run all tests
dotnet test Core.Tests/Core.Tests.csproj --verbosity normal

# Run with detailed output
dotnet test Core.Tests/Core.Tests.csproj --logger "console;verbosity=detailed"
```

## Integration Tests (Future Work)
The SaveEngine requires game DLL types from Space Engineers 2. These can be tested through:
1. **Integration test fixtures** - Mock or stub game entities for isolation
2. **End-to-end scenarios** - Load real save files and verify operations work

## Build Pipeline
Tests run automatically in:
- `deploy.ps1` - before publishing artifacts
- GitHub Actions workflow (`.github/workflows/build.yml`) - on PR/commit to main
- Pre-commit hook (`.git/hooks/pre-commit`) - before local commits

## Contributing
When adding new tests:
1. Create a test class in `UnitTests/`
2. Use `[Fact]` for unit tests, `[Theory]` for parameterized tests
3. Use FluentAssertions for readable assertions
4. Keep tests focused on public API behavior
5. Ensure tests don't depend on game DLL types unless using fixtures