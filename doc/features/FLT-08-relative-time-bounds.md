# FLT-08. Відносні межі часу: «останні N днів»

| | |
| --- | --- |
| Область | SQL: фільтри, сортування, оператори |
| Стан | реалізовано; перевірено на Trino 435, на живій Athena не перевірено |
| Хто керує | клієнт — у `where`; сервер — межі через політику партицій і межі складності |

## Призначення

Запити «за останній тиждень» клієнт зазвичай складає сам: бере поточну дату, віднімає сім днів і надсилає дві дати. Це має три вади: годинник клієнта не збігається з годинником рушія, кеш і повторне використання результату бачать однаковий текст запиту й віддають вчорашню відповідь, а проста перевірка партицій ([COST-06](COST-06-partition-column-policy.md), [COST-07](COST-07-partition-range-width.md)) не знає, що діапазон «останній тиждень» вузький. Оператори `inLast` і `inNext` дають діапазон від рушія: `current_date - INTERVAL '7' DAY` і далі.

## Використання

Потрібен `AddAthenaFiltering()`. Оператори є в фільтрах дат (`DateOnly`), моментів із поясом (`DateTimeOffset`) і без нього (`DateTime`).

| GraphQL | SQL |
| --- | --- |
| `day: { inLast: { days: 7 } }` | `("day" >= current_date - INTERVAL '7' DAY AND "day" <= current_date)` |
| `day: { inNext: { days: 3 } }` | `("day" >= current_date AND "day" <= current_date + INTERVAL '3' DAY)` |
| `day: { inLast: { months: 1, days: 3 } }` | `("day" >= current_date - INTERVAL '1' MONTH - INTERVAL '3' DAY AND "day" <= current_date)` |
| `seen: { inLast: { hours: 2 } }` (`DateTimeOffset`) | `("seen" >= current_timestamp - INTERVAL '2' HOUR AND "seen" <= current_timestamp)` |
| `created: { inLast: { days: 1 } }` (`DateTime`) | `("created" >= localtimestamp - INTERVAL '1' DAY AND "created" <= localtimestamp)` |
| `days: { some: { inLast: { days: 5 } } }` (масив дат) | `any_match("days", x -> (x >= current_date - INTERVAL '5' DAY AND x <= current_date))` |

Проміжок `RelativeTimeSpanInput` має частини `years`, `months`, `days`, `hours`, `minutes`, `seconds`: вони складаються (`{ months: 1, days: 3 }` — місяць і три дні). Діапазон завжди має обидва кінці: від зсунутого моменту до «зараз» для `inLast`, від «зараз» для `inNext`.

## Особливості й обмеження

- **«Зараз» — час рушія:** `current_date` для дати, `current_timestamp` для моменту з поясом, `localtimestamp` для моменту без пояса. Часовий пояс сесії рушія визначає, де закінчується «сьогодні».
- **Результат не кешується і не повторно використовується.** `current_date` та інші годинникові функції — недетерміновані вирази, тож шлюз ставить запиту нульові `CacheDuration` і `ResultReuseMaxAge` ([SEC-12](SEC-12-nondeterministic-expressions.md)); клієнт цього не просить. `current_timestamp` і `localtimestamp` додано до переліку функцій, дозволених у згенерованому SQL ([SEC-11](SEC-11-sql-source-check.md)).
- **Проміжок перевіряється:** частина не від'ємна й не більша за 1 000 000; хоча б одна частина більша за нуль; для дати годин, хвилин і секунд немає: проміжок її `inLast` і `inNext` — `RelativeDateSpanInput` лише з роками, місяцями й днями ([HC-07](HC-07-untranslatable-schema.md)), а схема, зібрана з `removeUntranslatable: false`, відхиляє їх помилкою «A date has no time of day»; `null` — помилка. Усе це до відправлення в Athena.
- **Партиції.** Діапазон колонки-партиції з обома кінцями рахується фільтром по партиції ([COST-02](COST-02-partition-filter-guard.md)), і його ширина перевіряється межею `MaxRange` ([COST-07](COST-07-partition-range-width.md)). Ширину бібліотека міряє за годинником шлюзу на момент запиту, а рушій обчислює межі за своїм: розбіжність у секунди на ширині в дні не відчувається. Місяць і рік для цього рахуються календарно.
- **Не працює на колонці, яку партиція зберігає в іншій формі** (текст `yyyyMMdd`, окремі рік, місяць і день — [COST-08](COST-08-partition-date-formats.md)): повідомлення «does not work on … the partition stores it in another form». Відносну межу там не можна перетворити на порівняння зі збереженою формою без літерала, а літерал із часу шлюзу порушив би правило про недетерміновані вирази.
- Колонка типу `timestamp` без пояса порівнюється з `localtimestamp` у поясі сесії Athena (UTC); для `DateTime`, у яких лежать місцеві години, межі зсунуться.
- Умова — одна умова фільтра для меж складності ([SEC-05](SEC-05-filter-complexity-limits.md)).
- Перевірено модульними тестами (SQL, схема, проміжки, партиції, відсутність кешу) і на Trino 435 (14 запитів до рядків, розташованих відносно моменту створення таблиці, зокрема `DATE - INTERVAL '1' MONTH - INTERVAL '7' DAY`). На живій Athena не запускали.

## Пов'язані пункти

- [FLT-01](FLT-01-scalar-filters.md) — Скалярні фільтри
- [SEC-12](SEC-12-nondeterministic-expressions.md) — Недетерміновані вирази поза кешем
- [COST-02](COST-02-partition-filter-guard.md) — Обов'язковий фільтр по партиціях
- [COST-07](COST-07-partition-range-width.md) — Ширина діапазону партиції
- [FLT-09](FLT-09-date-part-filters.md) — Фільтр за частинами дати

---

[Усі можливості](README.md) · [Чекліст](../checklist.md)
