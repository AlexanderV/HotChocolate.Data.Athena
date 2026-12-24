# Можливості бібліотеки

Каталог реалізованих можливостей HotChocolate.Data.Athena: одна можливість — один файл. Тут лише загальні відомості й покажчик; усе, що стосується конкретної можливості, — на її сторінці.

- Що ще не реалізовано — у [чеклісті](../checklist.md).
- Хто чим керує, клієнт чи сервер, зведено в [матриці керування](../control.md).
- З чого почати — у [README проєкту](../../README.md).
- Коди помилок `ATHENA_*` і що робити, коли щось не так, — у [довіднику кодів помилок](../errors.md).

## Як влаштована сторінка

Файл називається `ПУНКТ-назва.md`, наприклад `FLT-02-array-and-nested-filters.md`. Пункт — це ідентифікатор із чекліста; область у ньому (`FLT`, `SEC`, `GQL`…) розшифровано на початку чекліста.

| Розділ сторінки | Що в ньому |
| --- | --- |
| Таблиця на початку | область, стан і хто керує поведінкою |
| Призначення | яку задачу розв'язує можливість і коли вона потрібна |
| Використання | код C#, GraphQL-запит і SQL, який з нього виходить |
| Особливості й обмеження | межі, типові значення, відомі дефекти, що не перевірено |
| Пов'язані пункти | інші можливості й відкриті пункти чекліста, яких це стосується |

Рядок «Хто керує» має одне з чотирьох значень:

| Значення | Що означає |
| --- | --- |
| клієнт | поведінку обирає автор GraphQL-запиту: аргументи, набір полів |
| сервер | поведінку задає розробник шлюзу: атрибути, код резолвера, `AthenaOptions` |
| клієнт у межах сервера | клієнт обирає, але лише з того, що сервер дозволив |
| бібліотека | працює завжди, вмикати нічого не потрібно |

## Спільне для всіх сторінок

- **Підключення.** Приклади припускають, що шлюз зареєстровано: `builder.Services.AddAthenaGateway(...)` і `builder.Services.AddGraphQLServer().AddQueryType<Query>().AddAthenaFiltering().AddSorting()`.
- **Налаштування.** Усі `o.Щось` у прикладах — властивості `AthenaOptions`; їх можна задати в коді або в секції `Athena` конфігурації.
- **SQL у прикладах** — це текст, який бібліотека справді надсилає в Athena; його перевіряють тести.
- **Помилки** повертаються як помилки GraphQL з кодом `ATHENA_*` у `extensions.code` (перелік — клас `AthenaErrorCodes`).
- **Перевірка.** Згенерований SQL виконується в інтеграційних тестах на Trino 435 — рушії, на якому побудовано Athena engine v3. На живій Athena бібліотеку ще не запускали; де це важливо, сторінка каже про це окремо. Докладніше — у [описі тестування](../testing.md).
- **Дефекти.** Сторінки `BUG-…` описують виправлену хибну поведінку: що було не так і як є тепер.

## Покажчик

### API Athena і життєвий цикл запиту

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [API-01](API-01-query-lifecycle.md) | Життєвий цикл запиту | бібліотека |
| [API-02](API-02-idempotent-start-and-result-reuse.md) | Ідемпотентний старт і повторне використання результатів | сервер |
| [API-03](API-03-execution-parameters.md) | Параметризоване виконання | сервер |
| [API-04](API-04-stored-result-paging.md) | Сторінки зі збереженого результату | клієнт і сервер |
| [API-05](API-05-stop-queries-on-shutdown.md) | Зупинка запитів при зупинці хоста | бібліотека |
| [API-06](API-06-workgroup-check-at-startup.md) | Перевірка workgroup під час старту | сервер |
| [API-07](API-07-table-check-at-startup.md) | Звірка сутностей із таблицями під час старту | сервер |
| [API-08](API-08-query-length-limit.md) | Межа довжини SQL і розбиття великих списків | сервер |
| [API-20](API-20-settings-layers.md) | Шари серверних налаштувань: глобально, сутність, поле | сервер |
| [API-14](API-14-workgroup-per-query.md) | Workgroup, каталог і база на рівні запиту | сервер |
| [API-09](API-09-batch-status-polling.md) | Спільне опитування стану запитів (`BatchGetQueryExecution`) | сервер |
| [API-10](API-10-long-running-queries.md) | Тривалі запити: старт, стан і скасування за ідентифікатором | сервер |
| [API-11](API-11-streaming-results.md) | Потокове читання результату (`StreamAsync`) | сервер |
| [API-13](API-13-result-from-s3.md) | Читання результату з S3 замість `GetQueryResults`; `NULL` і порожній рядок у CSV (TYPE-10) | сервер |
| [API-16](API-16-query-history.md) | Історія запитів і статистика етапів (`IAthenaHistory`) | сервер |
| [API-17](API-17-result-configuration.md) | Шифрування, власник бакета й ACL результатів | сервер |
| [API-18](API-18-column-types.md) | Типи колонок результату (`AthenaColumnInfo`) | автоматично |
| [API-19](API-19-full-statistics.md) | Повна статистика запиту | сервер |
| [API-21](API-21-typed-literal-parameters.md) | Дати й час як параметри виконання (`ParameterizeTypedLiterals`) | сервер |
| [API-22](API-22-idempotency-key.md) | Ключ ідемпотентності запиту клієнта (`ClientRequestToken`) | сервер |
| [API-23](API-23-sql-attribution.md) | Коментар-атрибуція на початку SQL | сервер |
| [API-24](API-24-failure-metrics.md) | Категорія й тип помилки Athena як теги метрики | бібліотека |
| [API-25](API-25-api-rate-limit.md) | Обмежувач частоти викликів API | сервер |
| [API-27](API-27-named-queries.md) | Збережені запити Athena (named queries) як поля GraphQL | клієнт у межах сервера |
| [API-32](API-32-sdk-retries.md) | Повтори AWS SDK й повтори шлюзу: `SdkRetries` | сервер |

### Вартість і партиції

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [COST-01](COST-01-row-limit.md) | Ліміт рядків: `skip` і `take` | клієнт у межах сервера |
| [COST-02](COST-02-partition-filter-guard.md) | Обов'язковий фільтр по партиціях | сервер |
| [COST-03](COST-03-offset-limit.md) | Межа для `skip` | клієнт у межах сервера |
| [COST-04](COST-04-scan-budget.md) | Бюджет сканування на GraphQL-запит | сервер |
| [COST-05](COST-05-query-count-limit.md) | Ліміт запитів на GraphQL-запит | сервер |
| [COST-06](COST-06-partition-column-policy.md) | Політика партицій на колонку | сервер |
| [COST-07](COST-07-partition-range-width.md) | Ширина діапазону партиції | сервер |
| [COST-08](COST-08-partition-date-formats.md) | Дата в партиції: формат і складені партиції | сервер |
| [COST-09](COST-09-iceberg-hidden-partitioning.md) | Приховане партиціювання Iceberg | сервер |
| [COST-10](COST-10-relation-partition-pushdown.md) | Партиції батьків у запиті зв'язку | сервер |
| [COST-11](COST-11-stop-query-over-budget.md) | Зупинка запиту, що перевищив бюджет | сервер |
| [COST-12](COST-12-partition-metadata.md) | Метадані партицій як дані (`IAthenaPartitions`) | сервер; поля оголошує застосунок |
| [COST-13](COST-13-scan-budget-reservation.md) | Резервування бюджету для паралельних запитів | сервер; клієнт звужує бюджет |
| [COST-14](COST-14-capped-total-count.md) | `totalCount` з верхньою межею й ознакою «понад N» | сервер; клієнт бачить ознаку |
| [COST-15](COST-15-count-with-page.md) | Сторінка й `totalCount` одним запитом | сервер |
| [COST-16](COST-16-result-size-limit.md) | Межа розміру результату в пам'яті | сервер |
| [COST-17](COST-17-cost-estimate.md) | Оцінка вартості в грошах і джерело результату в `extensions` | сервер вмикає, клієнт читає |
| [COST-18](COST-18-operation-settings.md) | Налаштування й бюджет відомої операції за хешем документа | сервер |
| [COST-19](COST-19-partition-filter-in-or-branches.md) | Фільтр по партиції в кожній гілці `or` | сервер; клієнт виконує вимогу фільтром |
| [COST-22](COST-22-limit-overflow-policy.md) | Що робити з `take` і `skip` понад межу | сервер; клієнт просить відмову |
| [COST-23](COST-23-default-cost-limits.md) | Типові межі вартості | сервер |

### Безпека й авторизація

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [SEC-01](SEC-01-sql-injection-protection.md) | Захист від SQL-ін'єкцій | бібліотека |
| [SEC-02](SEC-02-server-predicates.md) | Серверні предикати | сервер |
| [SEC-03](SEC-03-row-filters.md) | Глобальні фільтри рядків | сервер |
| [SEC-04](SEC-04-column-authorization.md) | Авторизація колонок у фільтрах, сортуванні й групуванні | сервер |
| [SEC-05](SEC-05-filter-complexity-limits.md) | Обмеження складності фільтра | сервер |
| [SEC-06](SEC-06-values-in-logs-and-traces.md) | Значення в журналах і трасах | сервер |
| [SEC-07](SEC-07-authorization.md) | Авторизація | сервер |
| [SEC-08](SEC-08-signed-cursors.md) | Підписані курсори | сервер |
| [SEC-09](SEC-09-server-predicate-expressions.md) | Серверні предикати з довільними операторами | сервер |
| [SEC-10](SEC-10-column-masking.md) | Маскування колонок | сервер |
| [SEC-11](SEC-11-sql-source-check.md) | Перевірка джерел у згенерованому SQL | сервер |
| [SEC-12](SEC-12-nondeterministic-expressions.md) | Недетерміновані вирази поза кешем | сервер |
| [SEC-13](SEC-13-cursor-encryption.md) | Шифрування вмісту курсора | сервер |
| [SEC-14](SEC-14-client-error-policy.md) | Політика помилок для клієнта | сервер |
| [SEC-15](SEC-15-computed-column-access.md) | Обчислювані колонки успадковують захист колонок, які читають | сервер |
| [SEC-16](SEC-16-sql-manifest.md) | Маніфест SQL збережених операцій: SQL, вердикти охоронців і підказки про вартість до випуску; `athena-entities manifest` | розробник |
| [SEC-17](SEC-17-column-authorization-in-factory-queries.md) | Авторизація колонок у запитах фабрики | сервер |
| [SEC-18](SEC-18-cursor-key-rotation.md) | Ротація ключа підпису курсорів | сервер |

### Багато орендарів

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [TEN-01](TEN-01-client-per-principal.md) | Клієнт Athena на орендаря чи користувача | сервер |
| [TEN-02](TEN-02-scan-quota.md) | Квота сканування на орендаря чи користувача | сервер; клієнт бачить залишок |
| [TEN-03](TEN-03-output-location-per-principal.md) | Місце результатів на орендаря чи користувача | сервер |
| [TEN-04](TEN-04-user-settings.md) | Шар користувача в налаштуваннях | сервер |
| [TEN-05](TEN-05-table-sets.md) | Безпечний вибір таблиці: набір таблиць із білим списком | сервер; клієнт обирає зі списку |
| [TEN-06](TEN-06-fair-concurrency.md) | Справедливий розподіл паралелізму між суб'єктами | сервер |

### SQL: фільтри, сортування, оператори

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [FLT-01](FLT-01-scalar-filters.md) | Фільтрація за скалярними полями | клієнт |
| [FLT-02](FLT-02-array-and-nested-filters.md) | Фільтри за масивами і вкладеними структурами | клієнт |
| [FLT-03](FLT-03-string-operators.md) | Розширені оператори рядків | клієнт |
| [FLT-04](FLT-04-map-filters.md) | Фільтри за `map` | клієнт |
| [FLT-05](FLT-05-json-field-filters.md) | Фільтри за JSON у рядковій колонці | клієнт; шляхи оголошує сервер |
| [FLT-06](FLT-06-custom-filter-operators.md) | Власні оператори фільтра | клієнт у межах сервера |
| [FLT-07](FLT-07-null-safe-negation.md) | `neq` і `nin`, які бачать рядки без значення | клієнт; сервер задає поведінку `neq` / `nin` |
| [FLT-08](FLT-08-relative-time-bounds.md) | Відносні межі часу: «останні N днів» | клієнт |
| [FLT-09](FLT-09-date-part-filters.md) | Фільтр за частинами дати | клієнт |
| [FLT-10](FLT-10-array-arguments.md) | Елементи масиву у відповіді: `where`, `skip`, `take` на полі-масиві | клієнт; сервер вмикає атрибутом |
| [FLT-13](FLT-13-like-operator.md) | Оператор `like` із шаблоном клієнта | клієнт; сервер вимикає оператори й обмежує довжину шаблону |
| [FLT-23](FLT-23-disable-filter-operators.md) | Вимкнення окремих операторів фільтра | сервер |
| [MIX-01](MIX-01-nested-row-sorting.md) | Сортування за вкладеними полями `row` | клієнт; сервер керує схемою, правами й масками |

### SQL: агрегації й аналітика

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [AGG-01](AGG-01-aggregations.md) | Агрегації | сервер |
| [AGG-02](AGG-02-client-shaped-aggregations.md) | Агрегації, якими керує GraphQL-запит | клієнт |
| [AGG-03](AGG-03-percentiles-time-buckets-null-order.md) | Перцентилі, групування за часом, порядок `NULL` в агрегаціях | клієнт |
| [AGG-04](AGG-04-having-approximate-rollup.md) | `HAVING`, наближені агрегати, `ROLLUP` | сервер |
| [AGG-05](AGG-05-window-functions.md) | Віконні функції над групами агрегації | сервер |
| [AGG-06](AGG-06-conditional-aggregates.md) | Умовні агрегати: `count_if`, `FILTER`, `bool_and` / `bool_or` | клієнт |
| [AGG-07](AGG-07-min-by-max-by.md) | `min_by` / `max_by`: значення з рядка з найбільшим ключем | клієнт |
| [AGG-08](AGG-08-collecting-aggregates.md) | Збиральні агрегати: `array_agg`, `listagg`, `map_agg` | клієнт |
| [AGG-09](AGG-09-computed-aggregate-fields.md) | Вирази над агрегатами: частка, середнє, відсоток | сервер |
| [AGG-10](AGG-10-latest-row-per-key.md) | Останній рядок на ключ (дедуплікація потоку змін) | сервер |
| [AGG-11](AGG-11-group-by-array-elements.md) | Групування за елементами масиву | клієнт |
| [AGG-12](AGG-12-grouping-sets.md) | `GROUPING SETS` з довільними наборами ключів | клієнт |
| [AGG-13](AGG-13-statistical-aggregates.md) | Статистичні агрегати: відхилення, дисперсія, кореляція, регресія | клієнт |
| [AGG-14](AGG-14-histograms.md) | Гістограми: `width_bucket`, `numeric_histogram`, `histogram` | клієнт; сервер задає межі й вмикає функції |
| [AGG-22](AGG-22-filter-by-window.md) | Відбір груп за результатом вікна | сервер |
| [AGG-23](AGG-23-conditions-on-aggregate-fields.md) | Умова клієнта на полі функції агрегації | клієнт |
| [AGG-24](AGG-24-map-aggregate.md) | `map_agg` з GraphQL | клієнт |
| [AGG-25](AGG-25-rolled-up-marks.md) | Позначка підсумкового рядка в `ROLLUP`, `CUBE` і `GROUPING SETS` | клієнт |
| [AGG-21](AGG-21-aggregation-settings.md) | Що сервер дозволяє в агрегації з GraphQL | сервер |
| [MIX-02](MIX-02-nested-row-aggregates.md) | Групування й агрегати за вкладеними полями `row` | клієнт; сервер керує схемою, правами й масками |
| [MIX-04](MIX-04-aggregate-cursor-paging.md) | Курсорна пагінація для агрегацій | клієнт: `first`, `after`; сервер вмикає поле-з'єднання |

### SQL: джерела, зв'язки, формати таблиць

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [SRC-01](SRC-01-relations-with-dataloader.md) | Зв'язки між таблицями без N+1 | сервер |
| [SRC-02](SRC-02-declarative-relations.md) | Декларативні зв'язки | клієнт у межах сервера |
| [SRC-03](SRC-03-rows-per-parent.md) | Не більше N дочірніх рядків на кожного батька | клієнт у межах сервера |
| [SRC-04](SRC-04-relation-projection-filter-sort.md) | Проєкція, фільтр і сортування в запитах зв'язків | клієнт |
| [SRC-05](SRC-05-resolver-field-columns.md) | Колонки для полів-резолверів | сервер |
| [SRC-06](SRC-06-time-travel-and-sampling.md) | Iceberg time travel і вибірка | клієнт у межах сервера |
| [SRC-26](SRC-26-client-argument-policy.md) | Політика аргументів клієнта | сервер |
| [SRC-28](SRC-28-sample-method-argument.md) | Метод вибірки з GraphQL: аргумент `sampleMethod` | клієнт у межах сервера |
| [SRC-07](SRC-07-computed-and-pseudo-columns.md) | Обчислювані колонки і псевдоколонки | сервер |
| [SRC-08](SRC-08-filter-by-related-rows.md) | Фільтр батьківських рядків за пов'язаною таблицею | клієнт у межах сервера |
| [SRC-09](SRC-09-join-for-to-one-relations.md) | `JOIN` для зв'язків «до одного» | сервер |
| [SRC-10](SRC-10-unnest-as-rows.md) | `UNNEST`: розгортання масиву в рядки як окреме поле | сервер, клієнт у межах сервера |
| [SRC-23](SRC-23-unnest-ordinality.md) | `UNNEST ... WITH ORDINALITY`: позиція елемента як поле | сервер, клієнт у межах сервера |
| [SRC-11](SRC-11-select-as-source.md) | Довільний `SELECT` розробника як джерело | сервер, клієнт у межах сервера |
| [SRC-20](SRC-20-union-of-tables.md) | Одне поле над кількома таблицями одного типу (`UNION ALL`) | сервер, клієнт у межах сервера |
| [SRC-12](SRC-12-composite-relation-keys.md) | Складені ключі зв'язків | сервер |
| [SRC-13](SRC-13-sort-by-related-column.md) | Сортування батьківських рядків за колонкою пов'язаної таблиці | клієнт у межах сервера |
| [SRC-14](SRC-14-expression-arguments.md) | Обчислювані колонки з аргументами поля | клієнт у межах сервера |
| [SRC-15](SRC-15-try-cast-columns.md) | Безпечне приведення брудних даних: `TryCast` | сервер |
| [SRC-16](SRC-16-iceberg-metadata-tables.md) | Таблиці метаданих Iceberg як поля | сервер, клієнт у межах сервера |
| [SRC-17](SRC-17-consistent-read.md) | Єдиний момент часу для запитів одного GraphQL-запиту | сервер, клієнт у межах сервера |
| [SRC-29](SRC-29-relation-settings.md) | Налаштування зв'язку на сервері: предикат і вікно пакетування | сервер |
| [MIX-03](MIX-03-relation-aggregates.md) | Кількість і агрегати дочірніх рядків на кожного батька | клієнт вибирає функції й рядки; сервер оголошує поле, ключі й дозволене |

### Типи даних і мапінг

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [TYPE-01](TYPE-01-scalar-types.md) | Скалярні типи | бібліотека |
| [TYPE-02](TYPE-02-complex-types.md) | Складні типи | бібліотека |
| [TYPE-03](TYPE-03-row-subfield-projection.md) | Проєкція підполів `row`: читаються лише вибрані вкладені поля | клієнт вибором полів |
| [TYPE-04](TYPE-04-bigint-as-string.md) | `bigint` рядком для клієнтів JavaScript | сервер |
| [TYPE-05](TYPE-05-value-converters.md) | Конвертери значень: епоха ↔ момент, `'Y'` / `'N'` ↔ `bool`, рядкова дата ↔ `DateOnly` | сервер |
| [TYPE-06](TYPE-06-uuid-literal.md) | Колонка `uuid` і літерал `UUID '…'` | сервер |
| [TYPE-07](TYPE-07-local-date-time.md) | Місцевий час: `timestamp` без пояса як настінний годинник, скаляр `LocalDateTime` | сервер |
| [TYPE-08](TYPE-08-records-and-constructors.md) | Records і типи без конструктора за замовчуванням, `required` | бібліотека |
| [TYPE-09](TYPE-09-column-naming-policy.md) | Політика іменування колонок: `snake_case` для збірки чи типу | сервер |
| [TYPE-12](TYPE-12-interval-timespan.md) | Тип `interval day to second` як `TimeSpan` | бібліотека |
| [TYPE-13](TYPE-13-ipaddress.md) | Тип `ipaddress` як `IPAddress`: скаляр `IpAddress`, літерал `IPADDRESS '…'`, порядок за адресою | бібліотека |

### GraphQL

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [GQL-01](GQL-01-projection.md) | Проєкція: лише запитані поля | клієнт |
| [GQL-02](GQL-02-sorting.md) | Сортування | клієнт |
| [GQL-03](GQL-03-graphql-language-features.md) | Можливості мови GraphQL | клієнт |
| [GQL-04](GQL-04-offset-paging.md) | Offset-пагінація з `totalCount` | клієнт |
| [GQL-05](GQL-05-cursor-paging.md) | Курсорна пагінація (Relay connections) | клієнт |
| [GQL-06](GQL-06-distinct.md) | `DISTINCT` | клієнт у межах сервера |
| [GQL-07](GQL-07-query-options-as-arguments.md) | Параметри запиту як аргументи поля | клієнт у межах сервера |
| [GQL-08](GQL-08-backward-cursor-paging.md) | Курсорна пагінація назад | клієнт |
| [GQL-25](GQL-25-request-directive.md) | Директива операції `@athena` | клієнт у межах сервера |
| [GQL-09](GQL-09-entity-key.md) | Ключ сутності `[AthenaKey]` | розробник |
| [MIX-05](MIX-05-composite-key-paging.md) | Складений унікальний ключ у курсорній пагінації | розробник |
| [MIX-06](MIX-06-snapshot-cursors.md) | Знімок Iceberg у курсорі: усі сторінки обходу з однієї версії таблиці | сервер |
| [MIX-08](MIX-08-nested-sort-cursors.md) | Курсорні сторінки за полем рядка: `order` за вкладеним полем із курсором | клієнт |
| [MIX-09](MIX-09-aggregate-relations.md) | Зв'язок у типі результату агрегації: ключ групи → рядок довідника | сервер, клієнт |
| [MIX-10](MIX-10-aggregation-key-relations.md) | Зв'язок у `keys` клієнтської агрегації: ключ групи → рядки довідника | клієнт, сервер |
| [MIX-11](MIX-11-hierarchy-column-filters.md) | Фільтр і сортування базового типу ієрархії за колонками підтипів | клієнт |
| [MIX-12](MIX-12-full-scan-defaults.md) | Згода `fullScan: true` прибирає типові умови на колонки партицій | клієнт у межах сервера |
| [GQL-10](GQL-10-interfaces-and-unions.md) | Інтерфейси та union над таблицею з дискримінатором | клієнт у межах сервера |
| [GQL-11](GQL-11-defer.md) | `@defer`: `totalCount`, агрегації й зв'язки після решти відповіді | клієнт у межах сервера |
| [GQL-12](GQL-12-partition-contract-in-the-schema.md) | Вимоги партицій у схемі: описи й обов'язковий фільтр | сервер |
| [GQL-13](GQL-13-default-filter.md) | Типовий `where` від сервера | клієнт у межах сервера |
| [GQL-14](GQL-14-explain-and-dry-run.md) | SQL і план у відповіді, режим «не виконувати» | клієнт у межах сервера |
| [GQL-15](GQL-15-null-placement.md) | Порядок `NULL` у сортуванні | клієнт у межах сервера |
| [GQL-16](GQL-16-server-sort-order.md) | Сортування з боку сервера: типове й примусове | сервер |
| [GQL-21](GQL-21-scalar-specifications.md) | `@specifiedBy` і описи власних скалярів: `BigInt`, `BigDecimal`, `LocalDateTime` | бібліотека |
| [FLT-20](FLT-20-ignore-case-sorting.md) | Сортування без урахування регістру | клієнт у межах сервера |
| [GQL-26](GQL-26-full-scan-consent.md) | Згода клієнта на повне сканування: `fullScan: true` | клієнт у межах сервера |

### Hot Chocolate

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [HC-01](HC-01-settings-consistency-check.md) | Узгодження налаштувань Hot Chocolate і шлюзу | сервер |
| [HC-02](HC-02-schema-without-code.md) | Схема без коду: `AddAthenaEntity<T>` | клієнт у межах сервера |
| [HC-03](HC-03-athena-defaults.md) | Fluent API, schema-first і `AddAthenaDefaults()` | сервер |
| [HC-04](HC-04-cost-weights.md) | Ваги для аналізу вартості Hot Chocolate: `AddAthenaCostWeights` | сервер |
| [HC-05](HC-05-greendonut-data.md) | Інтеграція з `GreenDonut.Data`: `QueryContext<T>`, `PagingArguments`, `Page<T>` | сервер |
| [HC-06](HC-06-nested-connections.md) | Пагінація вкладених зв'язків: `Connection<T>` на кожного батька | клієнт у межах сервера |
| [HC-07](HC-07-untranslatable-schema.md) | Схема без того, що бібліотека не транслює: `where` і `order` | сервер |
| [HC-08](HC-08-by-key-batching.md) | Пакетування полів «запис за ключем»: `IN (...)` замість запиту на кожне поле | сервер |
| [HC-09](HC-09-diagnostic-event-listener.md) | Власні діагностичні події: старт, завершення, повтор, тротлінг, кеш, приєднання до виконуваного запиту | сервер |
| [HC-10](HC-10-untyped-rows.md) | Рядок без класу сутності: `AthenaRow`, запит за назвами колонок, опис таблиць із каталогу | сервер |
| [HC-11](HC-11-dynamic-schema.md) | Динамічна схема з каталогу таблиць: поля сутностей без класів, оновлення при зміні каталогу | сервер |
| [HC-12](HC-12-entity-generation.md) | Класи сутностей з каталогу таблиць: команда `athena-entities` і `AthenaEntityGenerator` | розробник |
| [HC-17](HC-17-final-query-stage.md) | Останнє слово сервера: другий етап перехоплювача | сервер |

### Стійкість, кеш і продуктивність

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [PERF-01](PERF-01-throttling-and-retries.md) | Тротлінг і повтори | сервер |
| [PERF-02](PERF-02-single-flight-and-cache.md) | Об'єднання однакових запитів і кеш шлюзу | сервер |
| [PERF-03](PERF-03-bounded-queue.md) | Обмежена черга шлюзу | сервер |
| [PERF-04](PERF-04-jitter.md) | Випадкове відхилення в паузах повторів і опитування | сервер |
| [PERF-05](PERF-05-circuit-breaker.md) | Circuit breaker на збої Athena | сервер |
| [PERF-06](PERF-06-cache-memory-bounds.md) | Кеш шлюзу: межа пам'яті й витіснення | сервер |
| [PERF-07](PERF-07-distributed-cache.md) | Розподілений кеш результатів | сервер |
| [PERF-08](PERF-08-execution-index.md) | Спільний індекс «запит → QueryExecutionId» | сервер |
| [PERF-09](PERF-09-max-age-argument.md) | Вік результату: аргумент `maxAge` поля й `.WithMaxAge()` | клієнт у межах сервера |
| [PERF-11](PERF-11-cache-invalidation.md) | Скидання кешу шлюзу за таблицею і повне | сервер |
| [PERF-12](PERF-12-stale-while-revalidate.md) | Протермінований результат кешу з оновленням у фоні | сервер |
| [PERF-13](PERF-13-cache-warmup.md) | Прогрівання кешу заданими операціями при старті й за розкладом | сервер |
| [PERF-14](PERF-14-priority-classes.md) | Класи пріоритету запитів у черзі шлюзу: workgroup, місце в черзі, вибір клієнта | сервер, клієнт |
| [PERF-15](PERF-15-resilience-policy.md) | Політика викликів до Athena ззовні: конвеєр Polly (`Microsoft.Extensions.Resilience`) | сервер |
| [MIX-07](MIX-07-snapshot-cache.md) | Кеш, прив'язаний до знімка Iceberg: результат живе, доки таблиця має знімок | сервер |

### Спостережуваність і аудит

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [OBS-01](OBS-01-statistics-and-logging.md) | Статистика і журналювання | бібліотека |
| [OBS-02](OBS-02-audit.md) | Аудит запитів | сервер |
| [OBS-03](OBS-03-response-statistics-and-opentelemetry.md) | Статистика у відповіді та OpenTelemetry | сервер |
| [OBS-04](OBS-04-health-check.md) | Health check | сервер |
| [OBS-11](OBS-11-deep-readiness-check.md) | Глибока перевірка готовності: liveness і readiness окремо, `SELECT 1`, кеш проби, стан circuit breaker | сервер |
| [OBS-05](OBS-05-metric-dimensions.md) | Виміри метрик: workgroup, таблиця, поле, операція, орендар, клас пріоритету, з межею кількості значень | сервер |
| [OBS-06](OBS-06-more-metrics.md) | Додаткові метрики: кеш, приєднання, повтори, тротлінг, черга, розмір результату, опитування, скасовані запити | сервер |
| [OBS-12](OBS-12-statistics-on-demand.md) | Статистика у відповіді на вимогу: клієнт просить, сервер вирішує для кожного запиту | клієнт у межах сервера |
| [OBS-13](OBS-13-audit-of-refusals.md) | Аудит відмов до запиту | сервер |
| [OBS-09](OBS-09-log-scopes.md) | Області журналювання з іменем операції й шляхом поля | сервер |
| [OBS-08](OBS-08-slow-query-log.md) | Журнал повільних і дорогих запитів: пороги часу, обсягу й ціни, запис у журнал, подія й лічильник | сервер |

### Конфігурація, сумісність, DX

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [DX-01](DX-01-options-validation.md) | Перевірка налаштувань під час старту | бібліотека |
| [DX-02](DX-02-exception-types.md) | Типи винятків шлюзу: `AthenaException` і підтипи за групою коду, з кодом, групою, id запиту й тим, чого клієнт не бачить | розробник застосунку |
| [DX-03](DX-03-roslyn-analyzers.md) | Аналізатори Roslyn: партиція, SQL з рядків, сторінки без порядку, `AllowFullScan()` без причини | розробник (збирання) |
| [DX-04](DX-04-testing-package.md) | Пакет для тестів застосунку: підставний виконавець із записом SQL, заготовленими результатами й імітацією збоїв | сервер |
| [DX-06](DX-06-configuration-binding.md) | Прив'язка до конфігурації: `AddAthenaGateway(configuration.GetSection("Athena"))` з перевіркою ключів і значень | сервер |

### Виправлені дефекти

| Пункт | Можливість | Хто керує |
| --- | --- | --- |
| [BUG-01](BUG-01-null-in-lists.md) | `null` у списках `in` / `nin` | бібліотека |
| [BUG-02](BUG-02-large-decimals.md) | Числа `decimal` понад 28 цифр | сервер |
| [BUG-03](BUG-03-timestamp-literals.md) | Літерали часу без поясу | бібліотека |
| [BUG-04](BUG-04-null-in-non-null-fields.md) | `NULL` у полі, що його не приймає | сервер |
| [BUG-05](BUG-05-invalid-values.md) | Значення, які не вдається прочитати | сервер |
| [BUG-06](BUG-06-table-names.md) | Імена таблиць із крапками | сервер |
| [BUG-07](BUG-07-nan-and-infinity.md) | `NaN` та `Infinity` | клієнт і сервер |
| [BUG-08](BUG-08-enum-storage.md) | Enum числом або з власними значеннями | сервер |
| [BUG-09](BUG-09-cursor-paging-over-distinct.md) | Курсорна пагінація унікальних рядків | клієнт |
| [BUG-10](BUG-10-distinct-with-resolver-fields.md) | `DISTINCT` і поля-резолвери | сервер |
| [BUG-11](BUG-11-distinct-sorting.md) | `DISTINCT` і сортування | клієнт |
| [BUG-12](BUG-12-total-timeout.md) | Загальний дедлайн запиту | сервер |
| [BUG-13](BUG-13-char-padding.md) | Доповнення пробілами в `char(n)` | сервер |
| [BUG-14](BUG-14-nested-row-fields.md) | Імена полів у вкладених `row` | сервер |
| [BUG-15](BUG-15-dates-beyond-dotnet-range.md) | Дати поза діапазоном .NET | сервер |
| [BUG-16](BUG-16-header-row.md) | Рядок заголовка в результаті | бібліотека |
| [BUG-17](BUG-17-truncated-results.md) | Повнота пакетних читань | сервер |
| [BUG-18](BUG-18-timestamp-precision.md) | Точність часу в літералах | бібліотека |
| [BUG-19](BUG-19-time-zones.md) | Час із часовим поясом | бібліотека |
| [BUG-20](BUG-20-nested-dates-times-binaries.md) | Вкладені дати, час і двійкові значення | бібліотека |
| [BUG-21](BUG-21-relation-batch-window.md) | Вікно пакетування зв'язків | сервер |
| [BUG-22](BUG-22-time-travel-with-sampling.md) | Time travel разом із вибіркою | клієнт у межах сервера |
| [BUG-23](BUG-23-paging-arguments-on-relations.md) | `skip` і `take` на полі зв'язку | сервер |
| [BUG-24](BUG-24-renamed-filter-and-sort-arguments.md) | Перейменовані аргументи фільтра й сортування | бібліотека |
| [BUG-25](BUG-25-counts-beyond-int.md) | `totalCount` понад 2 147 483 647 | бібліотека |
| [BUG-26](BUG-26-single-flight-cancellation-race.md) | Гонка в об'єднанні однакових запитів | бібліотека |
| [BUG-27](BUG-27-synchronous-dispose.md) | Зупинка запитів при синхронному звільненні | бібліотека |
| [BUG-28](BUG-28-relation-key-types.md) | Ключі зв'язку різних типів | сервер |
| [BUG-29](BUG-29-strict-queue-limit.md) | Сувора межа черги | сервер |
| [BUG-30](BUG-30-cursor-paging-over-nan.md) | Курсорна пагінація за колонкою з `NaN` | сервер |
| [BUG-31](BUG-31-fallback-column-authorization.md) | Колонка, що читається, коли вибірка не називає жодної | сервер |
| [BUG-32](BUG-32-rollup-by-expression.md) | `ROLLUP` / `CUBE` за виразом | бібліотека |
| [BUG-33](BUG-33-percentile-of-decimal.md) | Перцентиль колонки `decimal` | бібліотека |
| [BUG-34](BUG-34-computed-sort-key-behind-select-item.md) | Сортування за обчислюваною колонкою, джерело якої вибрано виразом | бібліотека |
| [BUG-35](BUG-35-factory-limits-per-field.md) | Запити фабрики рахувалися окремо для кожного поля | бібліотека |
| [BUG-36](BUG-36-group-pages-without-order.md) | Сторінки груп агрегації без порядку | бібліотека |

## Як додати сторінку

Сторінка пишеться до коду: порядок роботи над пунктом — документація → тести → реалізація → тести проходять → позначка в чеклісті.

1. Візьміть ідентифікатор пункту з [чекліста](../checklist.md) і створіть файл `ПУНКТ-назва.md` (назва — англійською, малими літерами через дефіс).
2. Дотримуйтеся розділів із таблиці вище, у тому самому порядку. Розділ, якому нічого сказати, пропускається, решта не перейменовуються.
3. Абзац і пункт списку пишіть одним рядком, без переносів за довжиною: редактор і переглядач перенесуть текст самі, а вставлені переноси на іншій ширині ламають його.
4. Додайте рядок у покажчик і посилання на неї до пункту в чеклісті, як у вже реалізованих пунктів.

Описи ще не реалізованих можливостей, написані наперед, лежать у [drafts](../drafts/).
