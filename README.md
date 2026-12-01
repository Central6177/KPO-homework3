# ВышBuild (ДЗ №3 по КПО)

Сервис для приема домашних работ и быстрой проверки. Написан на C# (.NET 10, ASP.NET Core), поднимается через Docker Compose.

## Как разрезаны ответственности Store / Analyze / Gateway

Есть три отдельных сервиса, у каждого есть свое хранилище, а между собой они связаны по HTTP.

1. **File Storing (`src/VyshBuild.FileStoring`)**
   Хранит файлы и записи о сдачах. Когда приходит работа, сервис сохраняет файл на диск, считает SHA-256 и номер попытки студента, дописывает метаданные и умеет потом отдать файл обратно по `fileId`. Про проверку кода этот сервис ничего не знает.

2. **File Analysis (`src/VyshBuild.FileAnalysis`)**
   Отвечает только за проверку "на сборку", хранение отчетов (`/data/reports.json`), сводку по заданию и HTML-странички с результатами. Чтобы проверить работу, по HTTP скачивает файл у `FileStoring`, прогоняет проверки и сохраняет отчет.

3. **API Gateway (`src/VyshBuild.Gateway`)**
   Единственная точка входа. Принимает запросы от клиента, дергает нужные внутренние сервисы, следит за их доступностью и отдает веб-форму на `/` и Swagger на `/swagger`.

## Какой сценарий сдачи end-to-end (пошагово, кто кого вызывает)

1. Студент отправляет `POST /api/submissions` (форма `multipart/form-data`: `assignmentId`, `studentName`, опционально `studentGroup` и сам файл `file`) на **API Gateway**.
2. **Gateway** пересылает файл и метаданные в **File Storing** (`POST /internal/submissions`).
3. **File Storing** сохраняет файл, записывает факт сдачи и возвращает `submissionId` и `fileId`.
4. **Gateway** сразу синхронно вызывает **File Analysis** (`POST /internal/analyze`) и передает туда id сдачи, id файла и метаданные.
5. **File Analysis** скачивает файл у **File Storing** (`GET /internal/files/{fileId}/content`), проверяет его и сохраняет отчет (`BuildReport`).
6. **Gateway** отдает клиенту `201 Created`: данные сдачи, готовый отчет и ссылки на HTML-карточку билда, текстовый лог и скачивание файла.

Потом преподаватель может посмотреть сводку по заданию:
- в JSON: `GET /assignments/{assignmentId}/reports?mode=all|latest|best` (можно смотреть все попытки, только последние по каждому студенту или лучшие);
- в браузере (HTML-дашборд): `GET /api/assignments/{assignmentId}/dashboard`.

## Что происходит, если Store или Analyze недоступен;

 В Gateway все вызовы обернуты в `try/catch` на сетевые ошибки и таймауты:

- **Если недоступен `File Storing`**: Gateway вернет `503 Service Unavailable` (или `504` при таймауте) с понятным JSON, где указано, что упал именно `file-storing`. В `File Analysis` запрос даже не пойдет.
- **Если `File Storing` сработал, а `File Analysis` упал**: файл уже сохранен и не потеряется. Gateway вернет `503` (или `504`), но приложит в ответ `savedSubmission` (сохраненную сдачу) и ссылку `POST /api/submissions/{submissionId}/analyze`. Когда сервис анализа снова поднимется, можно  доанализировать работу без повторной загрузки файла.
- На `GET /health` всегда можно посмотреть, какие сервисы сейчас доступны (`ok` или `degraded`).

## Какой алгоритм «сборки/эвристики» выбрали и почему

В `src/VyshBuild.FileAnalysis/Analyzer.cs` сделал 5 эвристических проверок:

1. **Размер файла** - проверяю, что файл не 0 байт.
2. **Целостность архива** - если это `.zip`, проверяю, что архив нормально открывается, не пустой и без странных путей с `..`.
3. **Наличие исходного кода** - ищу файлы `.cs`, `.py`, `.cpp`, `.c`, `.java`, `.js`, `.ts`. Если студент прислал архив из одного `README.md`, проверка сразу ставит `Red`.
4. **Файл проекта / сборки** - для архивов проверяю наличие `.csproj`/`.sln`, `CMakeLists.txt`/`Makefile`, `requirements.txt`/`pyproject.toml`, `package.json`, `pom.xml`/`build.gradle`.
5. **Точка входа и скобки** - ищу точку входа (`Program.cs`/`Main`, `main.py`/`__main__`, `int main(` и т.д.) и проверяю базовый баланс `{` и `}` в исходниках.

В итоге у отчета три возможных статуса: `Green` (все нормально, `isSuccess: true`), `Warning` (собирается, но есть замечания, `isSuccess: true`) и `Red` (не прошло проверку, `isSuccess: false`).

## Как запустить

### Через Docker Compose

```bash
docker compose up --build
```

После запуска все работает на порте `8080`:
- `http://localhost:8080/` - веб-форма для загрузки работы и проверки статуса сервисов;
- `http://localhost:8080/swagger` - Swagger UI;
- `http://localhost:8080/health` - статус сервисов.

Также в `docs/VyshBuild.postman_collection.json` лежит Postman-коллекция со всеми основными запросами.

### Локально без Docker

Нужно запустить три сервиса в разных терминалах:
```bash
ASPNETCORE_URLS=http://localhost:8081 DATA_DIR=./data/storing dotnet run --project src/VyshBuild.FileStoring
ASPNETCORE_URLS=http://localhost:8082 DATA_DIR=./data/analysis FILE_STORING_URL=http://localhost:8081 dotnet run --project src/VyshBuild.FileAnalysis
ASPNETCORE_URLS=http://localhost:8080 FILE_STORING_URL=http://localhost:8081 FILE_ANALYSIS_URL=http://localhost:8082 dotnet run --project src/VyshBuild.Gateway
```

Запуск юнит-тестов:
```bash
dotnet test VyshBuild.sln
```

## Роль ИИ

ИИ использовал в конце для предварительной проверки готового проекта по критериям из ТЗ.
