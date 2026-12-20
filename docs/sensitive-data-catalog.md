# Catalogo de datos sensibles

Cada propiedad marcada con `[Sensitive]` debe aparecer aqui (lo verifica `DocumentationParityTests.EverySensitiveProperty_IsListedInTheCatalog`). El atributo lo hacen cumplir el modificador JSON `SensitiveJson` (respuestas HTTP y `SensitiveJson.Describe`) y el `SensitiveScrubber` que filtra todos los logs.

| Propiedad | Clasificacion | Estrategia | Donde se enmascara | Almacenamiento |
|---|---|---|---|---|
| `EmailAddress.Value` | PII | `Email` (`a***@dominio.com`) | Logs y cualquier serializacion con `SensitiveJson` | Columna `accounts.email` en PostgreSQL (cifrado en reposo del servicio gestionado) y cache Redis |
| `AccountResponse.Email` | PII | `Email` (`a***@dominio.com`) | Respuestas HTTP (el correo completo nunca sale de la API) | No se almacena: es una vista |
| `ItemInventoryDto.ItemInventoryType` | PII | `Email` (`a***@dominio.com`) | Respuestas del perfil BIAN (`CustomerReference`): el ejemplo transporta aqui el correo del titular | No se almacena: es una vista |

## Reglas adicionales

- Los logs pasan por `SensitiveScrubber`: correos, tokens JWT, cabeceras `Bearer` y pares `password=`/`SharedAccessKey=` se redactan aunque el desarrollador los incluya por error.
- Nunca se registran cuerpos de peticion completos. Para registrar un objeto se usa `SensitiveJson.Describe(obj)`.
- Las cadenas de conexion y claves viven en Azure Key Vault, no en archivos de configuracion.
- Agregar un campo sensible: marcarlo con `[Sensitive]`, anadirlo a esta tabla y cubrirlo con un test de enmascaramiento.
