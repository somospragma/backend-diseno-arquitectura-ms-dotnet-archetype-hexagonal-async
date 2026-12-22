# 0004. Baja logica y concurrencia optimista

- Estado: Aceptado

## Decision

- DELETE marca `deleted_at`; un filtro global de EF Core (`HasQueryFilter`) oculta las cuentas borradas en todas las consultas. La fila y el historial se conservan, y el evento `ACCOUNT_DELETED` se emite igualmente.
- Cada fila lleva `version` (bigint) como token de concurrencia. La version vive en la persistencia, no en el agregado `Account`: los puertos la entregan junto a la raiz como una `Revision` opaca (`Versioned<Account>`) y `UpdateAsync` recibe la revision esperada. El adaptador ejecuta `UPDATE ... WHERE version = <esperada>` y traduce `DbUpdateConcurrencyException` a 412. El `ETag` es la revision entre comillas; PUT y PATCH exigen `If-Match` (428 si falta, 412 si esta desactualizado) y DELETE lo acepta de forma opcional.
- Se eligio una columna de version gestionada por la aplicacion y no `xmin`: funciona igual en PostgreSQL y en las pruebas con SQLite, y el valor es un ETag legible.
- Los indices son parciales (`WHERE deleted_at IS NULL`) para que las filas borradas no penalicen las consultas.

## Consecuencias

- (+) Recuperacion de borrados accidentales a mano; auditoria.
- (-) La tabla crece: se necesita una politica de purga de filas con `deleted_at` antiguo (fuera del alcance del arquetipo).
