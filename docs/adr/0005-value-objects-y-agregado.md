# 0005. Value objects y agregado sin setters publicos

- Estado: Aceptado

## Decision

- `AccountId`, `EmailAddress` y `Money` son `record` sellados con constructor privado y fabrica validada. `AccountStatus` es un `enum` con codigos de transporte en `AccountStatusCodes`.
- `Account` no tiene setters publicos. Se crea con `Account.Open`, se rehidrata con `Account.Restore` y cambia con `Replace`, `Apply` y `Delete`, que validan antes de mutar (los cambios son atomicos: si un campo es invalido no se aplica ninguno).
- Las invariantes viven en el dominio; la validacion de la API solo produce mensajes por campo.
- Los adaptadores usan su propio modelo (`AccountEntity`, `CachedAccount`) y mapean hacia y desde el dominio.

## Consecuencias

- (+) Un estado invalido no se puede construir, ni siquiera por un adaptador.
- (-) Mas codigo de mapeo y DTOs especificos por adaptador.
