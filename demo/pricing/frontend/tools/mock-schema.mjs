// Hand-written fake GraphQL schema (as an introspection result) for the mock server and the self-test.
// Compact DSL: field = [typeString, args, description]; arg = typeString or [typeString, defaultValue, description].

const SCALARS = {
  String: 'Рядок UTF-8.', Int: 'Ціле 32 біт.', Float: 'Число з рухомою комою.', Boolean: 'true / false.', ID: 'Ідентифікатор.',
  Date: 'Дата без часу, ISO 8601 (2024-05-17).', Decimal: 'Точне десяткове число. Передається рядком або числом.', Long: '64-бітне ціле. Передається рядком.',
};

const DEFS = {
  Query: {
    kind: 'OBJECT', description: 'Корінь запитів демо-шлюзу.',
    fields: {
      sales: ['[Sale!]!', { first: ['Int', '100', 'Скільки рядків повернути'], skip: 'Int', where: 'SaleFilterInput', order: '[SaleSortInput!]' }, 'Плоский список продажів із фільтром і сортуванням.'],
      salesConnection: ['SaleConnection', { first: 'Int', after: 'String', where: 'SaleFilterInput', order: '[SaleSortInput!]' }, 'Продажі зі сторінками (курсорна пагінація).'],
      salesGroups: ['[SaleGroup!]!', { groupBy: '[SaleDimension!]!', where: 'SaleFilterInput', first: 'Int', orderBy: ['GroupMeasure', 'REVENUE', 'За чим впорядкувати групи'] }, 'Агрегат за вимірами: кількість, виручка, середній чек.'],
      byId: ['Sale', { id: 'ID!' }, 'Один рядок за ідентифікатором.'],
      slowReport: ['[Sale!]!', {}, 'Навмисно повільний запит (3 с) — щоб перевірити «Скасувати».'],
      guardRail: ['[Sale!]!', { where: 'SaleFilterInput' }, 'Завжди відповідає помилкою охоронного механізму.'],
    },
  },
  Sale: {
    kind: 'OBJECT', description: 'Один рядок продажу (чек-позиція).',
    fields: {
      id: ['ID!', {}, 'Ключ рядка.'], saleDate: ['Date!', {}, 'Дата продажу.'], branch: ['String!', {}, 'Філія.'], region: ['String!', {}, 'Регіон.'],
      product: ['String!', {}, 'Товар.'], category: ['String!', {}, 'Категорія.'], quantity: ['Int!', {}, 'Кількість.'], amount: ['Decimal!', {}, 'Сума продажу.'],
      cost: ['Decimal', {}, 'Собівартість.'], customerId: ['Long', {}, 'Ідентифікатор покупця.'], channel: ['Channel!', {}, 'Канал продажу.'], tags: ['[String!]', {}, 'Мітки.'],
      customer: ['Customer', {}, 'Покупець (вкладений об\'єкт).'],
    },
  },
  Customer: { kind: 'OBJECT', description: 'Покупець.', fields: { id: ['Long!', {}], name: ['String!', {}], segment: ['String', {}] } },
  SaleConnection: {
    kind: 'OBJECT', description: 'Сторінка продажів.',
    fields: { nodes: ['[Sale!]', {}], edges: ['[SaleEdge!]', {}], pageInfo: ['PageInfo!', {}], totalCount: ['Int!', {}] },
  },
  SaleEdge: { kind: 'OBJECT', fields: { cursor: ['String!', {}], node: ['Sale!', {}] } },
  PageInfo: { kind: 'OBJECT', fields: { hasNextPage: ['Boolean!', {}], hasPreviousPage: ['Boolean!', {}], startCursor: ['String', {}], endCursor: ['String', {}] } },
  SaleGroup: {
    kind: 'OBJECT', description: 'Група агрегату.',
    fields: { keys: ['SaleKeys!', {}, 'Значення вимірів групи.'], count: ['Long!', {}, 'Кількість рядків.'], revenue: ['Decimal!', {}, 'Сума amount.'], avgPrice: ['Decimal', {}, 'Середній чек.'] },
  },
  SaleKeys: { kind: 'OBJECT', fields: { branch: ['String', {}], region: ['String', {}], category: ['String', {}], channel: ['Channel', {}], month: ['Date', {}] } },
  Channel: { kind: 'ENUM', description: 'Канал продажу.', values: { STORE: 'Роздрібний магазин', ONLINE: 'Інтернет-магазин', MARKETPLACE: ['Маркетплейс', 'Використовуйте STORE або ONLINE'] } },
  SaleDimension: { kind: 'ENUM', values: { BRANCH: 'Філія', REGION: 'Регіон', CATEGORY: 'Категорія', CHANNEL: 'Канал', MONTH: 'Місяць' } },
  GroupMeasure: { kind: 'ENUM', values: { REVENUE: '', COUNT: '', AVG_PRICE: '' } },
  SortDirection: { kind: 'ENUM', values: { ASC: '', DESC: '' } },
  SaleFilterInput: {
    kind: 'INPUT_OBJECT', description: 'Фільтр продажів.',
    inputFields: { and: '[SaleFilterInput!]', or: '[SaleFilterInput!]', branch: 'StringOperationFilterInput', region: 'StringOperationFilterInput', category: 'StringOperationFilterInput', amount: 'DecimalOperationFilterInput', saleDate: 'DateOperationFilterInput', channel: 'ChannelOperationFilterInput' },
  },
  StringOperationFilterInput: { kind: 'INPUT_OBJECT', inputFields: { eq: 'String', neq: 'String', in: '[String!]', contains: 'String', startsWith: 'String' } },
  DecimalOperationFilterInput: { kind: 'INPUT_OBJECT', inputFields: { eq: 'Decimal', gt: 'Decimal', gte: 'Decimal', lt: 'Decimal', lte: 'Decimal' } },
  DateOperationFilterInput: { kind: 'INPUT_OBJECT', inputFields: { eq: 'Date', gt: 'Date', gte: 'Date', lt: 'Date', lte: 'Date' } },
  ChannelOperationFilterInput: { kind: 'INPUT_OBJECT', inputFields: { eq: 'Channel', in: '[Channel!]' } },
  SaleSortInput: { kind: 'INPUT_OBJECT', inputFields: { saleDate: 'SortDirection', amount: 'SortDirection', branch: 'SortDirection' } },
};

function parseTypeRef(str, kinds) {
  let s = str.trim();
  if (s.endsWith('!')) return { kind: 'NON_NULL', name: null, ofType: parseTypeRef(s.slice(0, -1), kinds) };
  if (s.startsWith('[')) return { kind: 'LIST', name: null, ofType: parseTypeRef(s.slice(1, -1), kinds) };
  return { kind: kinds[s] || 'SCALAR', name: s, ofType: null };
}

function inputValue(name, def, kinds) {
  let type = def;
  let defaultValue = null;
  let description = null;
  if (Array.isArray(def)) [type, defaultValue, description] = def;
  return { name, description, type: parseTypeRef(type, kinds), defaultValue };
}

export function buildIntrospection() {
  const kinds = {};
  for (const n of Object.keys(SCALARS)) kinds[n] = 'SCALAR';
  for (const [n, d] of Object.entries(DEFS)) kinds[n] = d.kind;
  const types = [];
  for (const [name, description] of Object.entries(SCALARS)) {
    types.push({ kind: 'SCALAR', name, description, specifiedByURL: name === 'Date' ? 'https://scalars.graphql.org/andimarek/local-date.html' : null, fields: null, inputFields: null, interfaces: null, enumValues: null, possibleTypes: null });
  }
  for (const [name, d] of Object.entries(DEFS)) {
    const t = { kind: d.kind, name, description: d.description || null, specifiedByURL: null, fields: null, inputFields: null, interfaces: d.kind === 'OBJECT' ? [] : null, enumValues: null, possibleTypes: null };
    if (d.kind === 'OBJECT') {
      t.fields = Object.entries(d.fields).map(([fname, [type, args, description]]) => ({
        name: fname, description: description || null,
        args: Object.entries(args || {}).map(([an, ad]) => inputValue(an, ad, kinds)),
        type: parseTypeRef(type, kinds), isDeprecated: false, deprecationReason: null,
      }));
    } else if (d.kind === 'INPUT_OBJECT') {
      t.inputFields = Object.entries(d.inputFields).map(([n, ty]) => inputValue(n, ty, kinds));
    } else if (d.kind === 'ENUM') {
      t.enumValues = Object.entries(d.values).map(([n, v]) => {
        const [desc, dep] = Array.isArray(v) ? v : [v, null];
        return { name: n, description: desc || null, isDeprecated: !!dep, deprecationReason: dep || null };
      });
    }
    types.push(t);
  }
  const bool = (n) => inputValue(n, 'Boolean', kinds);
  return {
    __schema: {
      queryType: { name: 'Query' }, mutationType: null, subscriptionType: null,
      types,
      directives: [
        { name: 'athena', description: 'Керування виконанням: статистика, SQL (explain), сухий прогін.', locations: ['QUERY', 'MUTATION'], isRepeatable: false, args: [bool('statistics'), bool('explain'), bool('dryRun')] },
        { name: 'include', description: 'Включає поле, якщо if = true.', locations: ['FIELD', 'FRAGMENT_SPREAD', 'INLINE_FRAGMENT'], isRepeatable: false, args: [inputValue('if', 'Boolean!', kinds)] },
        { name: 'skip', description: 'Пропускає поле, якщо if = true.', locations: ['FIELD', 'FRAGMENT_SPREAD', 'INLINE_FRAGMENT'], isRepeatable: false, args: [inputValue('if', 'Boolean!', kinds)] },
      ],
    },
  };
}

export const MOCK_DEFS = DEFS;
export const MOCK_KINDS = (() => {
  const kinds = {};
  for (const n of Object.keys(SCALARS)) kinds[n] = 'SCALAR';
  for (const [n, d] of Object.entries(DEFS)) kinds[n] = d.kind;
  return kinds;
})();
