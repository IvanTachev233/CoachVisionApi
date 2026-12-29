# Vision contracts (draft)

- `openapi/vision-v1.yaml`: the public `/v1/` API and webhooks (OpenAPI 3.1).
- `internal/raw-output/v1.json`: what the worker writes per video (JSON Schema 2020-12), with an example in `examples/`. Internal to Vision.
- `internal/worker-api/v1.json`: the worker's calls to the API and the answer (JSON Schema 2020-12), with examples the tests of both sides use. Internal to Vision. A deploy replaces the API first, then the worker, so the API has to understand the previous worker.

Check the API description from this folder:

```bash
npx @redocly/cli@2.76.0 lint openapi/vision-v1.yaml --config redocly.yaml
```

"Vision" and the server host are placeholders until the product is named (ADR 0016).
