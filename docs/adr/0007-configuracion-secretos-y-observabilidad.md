# 0007. Configuracion validada, Key Vault y observabilidad

- Estado: Aceptado

## Decision

- Toda configuracion se enlaza a clases `Options` con DataAnnotations y `ValidateOnStart`: el servicio no arranca con configuracion ausente o invalida. No hay hosts por defecto en `appsettings.json`; los valores locales viven en `appsettings.Development.json`. Existen perfiles `Staging` y `Production`.
- Los secretos vienen de Azure Key Vault cuando `KeyVault__Uri` esta definida (`DefaultAzureCredential`, recarga cada 30 minutos para rotar sin reiniciar). Sin ella se usan variables de entorno (local).
- Logs JSON de una linea con `timestamp`, `level`, `service`, `correlationId` y `traceId`, siempre filtrados por `SensitiveScrubber`.
- OpenTelemetry: trazas y metricas (ASP.NET Core, HttpClient, runtime, pool de Npgsql, EF Core y metricas de negocio con `System.Diagnostics.Metrics`). Azure Monitor se activa con `APPLICATIONINSIGHTS_CONNECTION_STRING`; OTLP con `OTEL_EXPORTER_OTLP_ENDPOINT`.
- `/health/live` (proceso) y `/health/ready` (PostgreSQL, Redis y Service Bus, cada uno solo si su adaptador esta presente).

## Consecuencias

- (+) Fallos de configuracion visibles al arrancar y no en la primera peticion.
- (-) Sin exportador activo no hay metricas fuera del proceso: el despliegue debe definir uno de los dos destinos.
