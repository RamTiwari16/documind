import { defineConfig } from 'orval';

// The API client is generated from the .NET OpenAPI snapshot (ADR-015). Re-create the snapshot first when the API changed:
//   cd backend && DOCUMIND_UPDATE_OPENAPI=1 dotnet test --filter OpenApiContractTests
// then `npm run api:generate` here, and commit both. CI regenerates and fails on a diff.
//
// Where the output goes follows the folder rules (spec 4.4, eslint.boundaries.js):
//   shared/api/models  types only (ui/ may import them: it may use shared/ but never core/)
//   core/api/generated HttpClient services (data-access/ may import them)
export default defineConfig({
  documind: {
    input: { target: '../backend/openapi/documind.v1.json' },
    output: {
      client: 'angular',
      mode: 'tags-split',
      target: 'src/app/core/api/generated',
      schemas: 'src/app/shared/api/models',
      clean: true,
      indexFiles: true,
      formatter: 'prettier',
      override: {
        // Overloads on: the upload needs `observe: 'events'` for its progress bar. Tests use HttpTestingController, not mocks of these services.
        angular: { provideIn: 'root', observeOverloads: true },
      },
    },
  },
});
