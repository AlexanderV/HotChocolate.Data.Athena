export default {
  id: 'transport',
  title: 'Транспорт: HTTP-методи POST і QUERY',
  icon: '🚚',
  intro: `GraphQL-запити зазвичай їдуть методом \`POST\`: тіло з текстом запиту, змінними й іменем операції. Для запитів, що *нічого не змінюють*, є точніший метод — **\`QUERY\`** з IETF-чернетки «The HTTP QUERY Method»: він безпечний та ідемпотентний, як \`GET\`, але несе вміст у тілі, як \`POST\`. Довгий запит не треба втискати в URL, а проксі й кеші знають, що виконання нічого не змінює.

Бекенд демо приймає обидва методи на одному ендпоінті \`/graphql\`: тіло те саме (\`{ query, operationName, variables }\`, \`Content-Type: application/json\`). Перемикач «HTTP-метод» у шапці визначає, яким методом клієнт надсилатиме *всі* запити; відповіді й помилки від цього не змінюються. Відповіді ендпоінта мають заголовок \`Accept-Query\`, яким сервер оголошує, що метод підтримується. \`QUERY\` ще чернетка: бібліотеки й проксі її підтримують не всюди, тому за замовчуванням лишається \`POST\`.`,
  items: [
    {
      id: 'http-method-query',
      title: 'Той самий запит двома методами',
      features: [],
      summary: 'Перемкніть «HTTP-метод» на QUERY й запустіть: відповідь та сама, а в рядку результату видно метод',
      explanation: `Запит нічим не відрізняється від звичайного: змінюється лише метод HTTP. Виконайте його з \`POST\`, потім із \`QUERY\`. Шлюз, кеш, ліміти й ролі працюють однаково, бо після перевірки бекенд передає запит Hot Chocolate як звичайний.

Перевірте руками: \`curl -X QUERY -H 'Content-Type: application/json' -d '{"query":"{ product(sku: \\"CDA6QD7A4Z7R84MV\\") { instanceType operatingSystem tenancy } }"}' http://localhost:8180/graphql\`.`,
      query: `query WhichMethod {
  product(sku: "CDA6QD7A4Z7R84MV") { sku instanceType family vcpu memory operatingSystem tenancy capacityStatus }
}`,
    },
    {
      id: 'http-query-mutation',
      title: 'QUERY — метод безпечний: мутація відхиляється',
      features: [],
      summary: 'З методом QUERY мутація дає 405 і Allow: POST; з POST — звичайну помилку схеми (мутацій у демо немає)',
      explanation: `Безпечний метод не має змінювати стан, тому бекенд розбирає текст запиту *до* виконання й пропускає через \`QUERY\` лише операції типу \`query\`. Мутацію чи підписку він відхиляє відповіддю \`405 Method Not Allowed\` із заголовком \`Allow: POST\` і помилкою \`HTTP_QUERY_SAFE_ONLY\` (так само GraphQL over HTTP поводиться з \`GET\`).

У демо мутацій немає, тому з \`POST\` цей запит дасть звичайну GraphQL-помилку валідації. Порівняйте відповіді в обох режимах.`,
      query: `mutation NotForQuery {
  refresh
}`,
      expectError: true,
    },
  ],
};
