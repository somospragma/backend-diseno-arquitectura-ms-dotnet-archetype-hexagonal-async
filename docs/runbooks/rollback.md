# Runbook: rollback de una version

El arquetipo no define como se despliega (lo hace la plataforma), pero el rollback tiene dos partes que si dependen del servicio: la imagen y el esquema de base de datos.

## 1. Decidir

Hacer rollback si tras la publicacion hay errores 5xx sostenidos, `/health/ready` en 503, aumento de `outbox.dead_lettered` o fallos de contrato en los consumidores.

## 2. Imagen / aplicacion

1. Volver a la imagen anterior (etiqueta con version patch y digest, ver `Dockerfile` y el historial del registro).
2. Verificar `/health/ready`, los logs sin errores y las metricas de negocio.

## 3. Base de datos (migraciones EF Core)

Las migraciones estan versionadas en `src/infrastructure/driven-adapters/Pragma.Accounts.Infrastructure.Persistence/Migrations`. La regla es **expandir y luego contraer**: una migracion nunca elimina ni renombra en el mismo release en que el codigo deja de usar la columna; asi la version anterior sigue funcionando con el esquema nuevo y el rollback de la imagen basta.

Si la migracion del release fallo o hay que revertirla:

1. Revisar el estado: `dotnet ef migrations list`.
2. Revertir al estado anterior con la CLI: `dotnet ef database update <MigracionAnterior> --connection "<cadena>"`.
3. Si la migracion destruyo datos no hay vuelta atras: restaurar desde el backup point-in-time de Azure Database for PostgreSQL a un servidor nuevo y apuntar el servicio a el.

Para aplicar migraciones en un entorno real se usa el bundle que genera CI (`dotnet ef migrations bundle`), no `MigrateOnStartup` (solo Development).

## 4. Eventos

El outbox es compatible hacia atras. Las entradas `PENDING` creadas por la version nueva con un `schemaVersion` mayor que el que entiende la anterior deben revisarse antes de reanudar el despachador (`Outbox__DispatcherEnabled=false` lo pausa).

## 5. Cierre

Registrar el rollback en el incidente (`incidentes.md`) y abrir la correccion con un test que reproduzca el fallo.
