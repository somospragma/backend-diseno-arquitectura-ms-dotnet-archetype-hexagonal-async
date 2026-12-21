# Contratos ISO 20022
Esta carpeta aloja los XSD oficiales del mensaje del perfil `iso20022` (camt.053.001 BankToCustomerStatement). Estan **versionados con el arquetipo** y fijados por checksum en `SOURCE` (mismo estilo que `contracts/bian/SOURCE`).
| Archivo | Mensaje | Uso | Origen |
|---|---|---|---|
| `camt.053.001.13.xsd` | camt.053.001.13 | Version por defecto (`Iso20022:Camt053Version=13`) | ISO 20022 Message Definitions, archive Bank-to-Customer Cash Management 2024/2025 |
| `camt.053.001.08.xsd` | camt.053.001.08 | Clientes CBPR+ (`Iso20022:Camt053Version=08`) | ISO 20022 Message Definitions, archive Bank-to-Customer Cash Management 2018/2019 |
Catalogo: https://www.iso20022.org/iso-20022-message-definitions
## Integridad
`SOURCE` lista cada XSD (`local:`) con su `sha256:`. El test `Camt053Tests.OfficialXsds_MatchTheChecksumsPinnedInSource` recalcula el hash de ambos archivos y falla si difieren. Para comprobarlo a mano:
```bash
shasum -a 256 contracts/iso20022/*.xsd
```
## Como se usan
- `Camt053XsdValidator` carga el XSD que corresponde a la version configurada; los tests validan el XML generado contra v13 y v08 y rechazan un mensaje sin `MsgId`, una moneda invalida y el namespace de la otra version.
- El test de validacion XSD solo se omite si el archivo falta (`XSD oficial no presente`); nunca se reporta como aprobado.
## Como actualizar un XSD
iso20022.org bloquea las descargas automaticas, por eso la actualizacion es manual y revisada:
1. Descargar el archivo del catalogo (https://www.iso20022.org/iso-20022-message-definitions, conjunto **Bank-to-Customer Cash Management**) de la edicion que se quiere adoptar y extraer el XSD del mensaje.
2. Copiarlo en esta carpeta con el nombre exacto `camt.053.001.<version>.xsd`, sustituyendo el existente.
3. Recalcular el checksum (`shasum -a 256 contracts/iso20022/camt.053.001.<version>.xsd`) y actualizar `sha256:` en `SOURCE`, junto con la edicion del archivo en `origin:`.
4. Si cambia el namespace o la estructura del subconjunto (`GrpHdr`, `Stmt/Id`, `Stmt/Acct/Id/IBAN`, `Stmt/Bal`), ajustar `Camt053Mapper` y sus tests.
5. Para anadir otra version (por ejemplo `.14`): agregarla en `Camt053Schema` (`VersionPattern`, `Of`), copiar el XSD, registrarlo en `SOURCE` y ampliar los tests (`Versions`).
6. Revisar el cambio en un pull request: el diff del `SOURCE` y del test de checksum es la evidencia de integridad.
