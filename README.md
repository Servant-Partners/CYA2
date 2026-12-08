# CYA2

.NET 10 Blazor fundraising-account application using MySQL, Dapper and Radzen.

## Development

Open the root `Cya2.sln` in Visual Studio. It includes all application and test projects; no separate Web or test-only solution is needed. The SDK is selected by `global.json` (currently `10.0.401`); see [local setup](docs/LOCAL_SETUP.md#net-sdk) for installation and verification.

## Documentation

- [Production review and consolidated backlog](docs/PRODUCTION_REVIEW.md) — current findings and now/pre-live/ongoing work.
- [Accessibility work list](docs/ACCESSIBILITY_TODO.md) — detailed workflow findings and browser acceptance for A14/B07/C05.
- [Local setup](docs/LOCAL_SETUP.md) and [Azure setup](docs/AZURE_SETUP.md).
- [Database schema and fixtures](database/README.md) and [MySQL integration tests](docs/DATABASE_TESTS.md).
- [Dependency security](docs/DEPENDENCY_SECURITY.md) and [health endpoints](docs/HEALTH_ENDPOINTS.md).
- [Cache architecture, including Web/Admin behavior](docs/CACHE_ARCHITECTURE.md).

Use synthetic data for development and pre-live acceptance. Never commit secrets or real donor/accounting exports. A successful build or health response is not production-readiness approval.
