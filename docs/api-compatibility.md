# Politica de compatibilidad de la API

## Version y contrato

- La version mayor va en la ruta: `/api/v1/...`. El contrato vigente es `docs/openapi/openapi.v1.json` (OpenAPI 3.1), generado por el codigo con `Microsoft.AspNetCore.OpenApi`.
- El contrato esta versionado en el repositorio. El test `ContractTests.OpenApiDocument_MatchesTheCommittedSpecification` falla si el codigo genera algo distinto de lo commiteado.
- La documentacion interactiva (`/swagger`) y el documento (`/openapi/v1.json`) se activan con `OpenApi__Enabled=true` (apagados por defecto, encendidos en Development y Staging).

## Cambios compatibles (permitidos en `v1`)

- Agregar endpoints, campos opcionales en respuestas o parametros de consulta opcionales.
- Agregar valores a enums de respuesta solo si el cliente esta documentado para ignorar desconocidos (no aplica a `status`: cualquier cambio de sus valores es incompatible).
- Endurecer rendimiento, limites de tasa por encima del uso real o mensajes de `detail`.

## Cambios incompatibles (exigen `v2`)

- Quitar o renombrar rutas, campos o codigos de error (`code`).
- Cambiar el tipo, el formato o la obligatoriedad de un campo existente.
- Cambiar el significado de un codigo HTTP o de un codigo de negocio.

## Proceso para cambiar el contrato

1. Cambiar el codigo.
2. Regenerar: `UPDATE_CONTRACTS=1 dotnet test --solution Pragma.Accounts.slnx` (reescribe `docs/openapi/openapi.v1.json` y `docs/schemas/account-event.v1.schema.json`).
3. Revisar el diff del contrato en el PR. Un diff que quite o estreche algo es un cambio incompatible y requiere nueva version.
4. Si el cambio es incompatible: nueva ruta `/api/v2`, `v1` se mantiene al menos 6 meses y se anuncia con la cabecera `Deprecation`/`Sunset` (RFC 8594).

## Eventos

Los eventos usan `schemaVersion` (`major.minor`) dentro del mensaje y el esquema JSON `docs/schemas/account-event.v1.schema.json`. Agregar campos opcionales sube el minor; cualquier otro cambio sube el major y crea un esquema `v2` nuevo mientras `v1` sigue publicandose hasta que los consumidores migren. `docs/asyncapi.yaml` describe el canal.

## Concurrencia y reintentos

PUT y PATCH exigen `If-Match` con el `ETag` recibido (412 si esta desactualizado, 428 si falta). POST admite `Idempotency-Key` para reintentos seguros.
