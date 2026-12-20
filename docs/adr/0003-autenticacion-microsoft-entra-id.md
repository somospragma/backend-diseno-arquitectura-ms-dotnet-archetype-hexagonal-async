# 0003. Autenticacion con Microsoft Entra ID

- Estado: Aceptado

## Decision

- JWT Bearer validado con `Microsoft.Identity.Web` (`AddMicrosoftIdentityWebApiAuthentication`): firma, emisor, audiencia y expiracion.
- Deny-by-default: `FallbackPolicy = RequireAuthenticatedUser`. Solo `/health/*` (y el documento OpenAPI cuando esta activo) son anonimos.
- Autorizacion por rol: App Role `Accounts.Admin` (claim `roles`) para operaciones privilegiadas (DELETE). Politica `AccountsAdmin`.
- Autorizacion por objeto (anti-IDOR): el `oid` del token se compara con `Account.OwnerId`; el administrador esta exento. La regla vive en el dominio (`Account.EnsureAccessibleBy`) para que ningun endpoint nuevo pueda olvidarla.
- Las pruebas usan un `AuthenticationHandler` de prueba para el flujo normal y ademas ejercitan la validacion real del JWT con una clave local (`JwtValidationTests`).

## Consecuencias

- (+) Sin almacenar credenciales de usuario; revocacion y MFA los gestiona Entra ID.
- (-) Los tokens deben llevar `oid` y `scp` o `roles` (Microsoft.Identity.Web rechaza los que no tienen ninguno).
- La validacion de emisor en produccion depende de la metadata de Entra (red); los tests fijan el emisor.
