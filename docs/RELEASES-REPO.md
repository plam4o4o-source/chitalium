# Публично хранилище за версиите

| Хранилище | Видимост | Съдържание |
|---|---|---|
| `plam4o4o-source/chitalium` | **частно** | изходен код, работни потоци |
| `plam4o4o-source/chitalium-releases` | **публично** | само GitHub Releases: инсталатор, пакети за обновяване, контролни суми |

Програмата проверява за обновявания в `chitalium-releases` без токен. Клиентите теглят инсталатора от
`https://github.com/plam4o4o-source/chitalium-releases/releases/latest`.

## Настройка (еднократно)

1. **Създайте хранилището.** GitHub → **New repository**:
   - име `chitalium-releases`, **Public**;
   - отметнете **Add a README file** (нужен е поне един commit, за да могат да се създават тагове).

   В README сложете само кратко описание и линк за изтегляне. Не слагайте код.
2. **Токен за публикуване.** GitHub → Settings → Developer settings → **Fine-grained personal access tokens** → Generate new token:
   - Repository access: **Only select repositories** → само `chitalium-releases`;
   - Permissions → Repository permissions → **Contents: Read and write**, нищо друго;
   - Expiration: 1 година (сложете си напомняне за подновяване).
3. **Запишете токена** в частното хранилище `chitalium` → Settings → Secrets and variables → Actions:
   - **Secrets** → New repository secret: `RELEASES_TOKEN` = токенът;
   - **Variables** → New repository variable: `RELEASES_REPO` = `plam4o4o-source/chitalium-releases`.

Токенът е криптиран таен ключ в GitHub Actions. Не се вижда в кода, в логовете и в програмата, и може да пише **само** в публичното хранилище с версиите. Ако изтече, най-много може да бъде публикувана версия от чужд човек. Затова при съмнение го изтрийте и създайте нов. За допълнителна защита подпишете инсталатора с Authenticode (таен ключ `SIGN_PARAMS`).

## Публикуване на версия

От частното хранилище: създайте таг `vX.Y.Z` или пуснете **Actions → Release → Run workflow** с име на таг. Работният поток:

1. компилира и тества;
2. създава инсталатора и пакетите с Velopack;
3. ги качва в `chitalium-releases` (stable → Latest, beta → Pre-release).

## Ако някога смените името

Програмата пази собственика и хранилището в настройките (Обновяване на програмата). Стойностите по подразбиране са в
`src/Chitalium.Updater/Contracts.cs` (`DefaultOwner`, `DefaultRepo`).
