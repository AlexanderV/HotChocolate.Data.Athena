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
      prices: ['[Price!]!', { first: ['Int', '100', 'Скільки рядків повернути'], skip: 'Int', where: 'PriceFilterInput', order: '[PriceSortInput!]' }, 'Плоский список цін із фільтром і сортуванням.'],
      pricesConnection: ['PriceConnection', { first: 'Int', after: 'String', where: 'PriceFilterInput', order: '[PriceSortInput!]' }, 'Ціни зі сторінками (курсорна пагінація).'],
      priceGroups: ['[PriceGroup!]!', { groupBy: '[PriceDimension!]!', where: 'PriceFilterInput', first: 'Int', orderBy: ['GroupMeasure', 'AVG_PRICE', 'За чим впорядкувати групи'] }, 'Агрегат за вимірами: кількість, середня й найбільша ціна.'],
      priceById: ['Price', { id: 'ID!' }, 'Один рядок за ідентифікатором.'],
      slowReport: ['[Price!]!', {}, 'Навмисно повільний запит (3 с) — щоб перевірити «Скасувати».'],
      guardRail: ['[Price!]!', { where: 'PriceFilterInput' }, 'Завжди відповідає помилкою охоронного механізму.'],
    },
  },
  Price: {
    kind: 'OBJECT', description: 'Одна ціна EC2 за годину.',
    fields: {
      id: ['ID!', {}, 'Ключ рядка.'], effectiveDate: ['Date!', {}, 'Дата, з якої діє ціна.'], instanceType: ['String!', {}, 'Тип інстанса.'], region: ['String!', {}, 'Регіон AWS.'],
      family: ['String!', {}, 'Сімейство типів.'], category: ['String!', {}, 'Категорія типів.'], vcpu: ['Int!', {}, 'Кількість vCPU.'], pricePerUnit: ['Decimal!', {}, 'Ціна за годину, USD.'],
      upfrontFee: ['Decimal', {}, 'Разовий платіж за резервування, USD.'], skuNumber: ['Long', {}, 'Числовий номер SKU.'], termType: ['TermType!', {}, 'Тип угоди.'], features: ['[String!]', {}, 'Особливості типу.'],
      product: ['Product', {}, 'Продукт (вкладений об\'єкт).'],
    },
  },
  Product: { kind: 'OBJECT', description: 'Продукт, до якого належить ціна.', fields: { id: ['Long!', {}], name: ['String!', {}], operatingSystem: ['String', {}] } },
  PriceConnection: {
    kind: 'OBJECT', description: 'Сторінка цін.',
    fields: { nodes: ['[Price!]', {}], edges: ['[PriceEdge!]', {}], pageInfo: ['PageInfo!', {}], totalCount: ['Int!', {}] },
  },
  PriceEdge: { kind: 'OBJECT', fields: { cursor: ['String!', {}], node: ['Price!', {}] } },
  PageInfo: { kind: 'OBJECT', fields: { hasNextPage: ['Boolean!', {}], hasPreviousPage: ['Boolean!', {}], startCursor: ['String', {}], endCursor: ['String', {}] } },
  PriceGroup: {
    kind: 'OBJECT', description: 'Група агрегату.',
    fields: { keys: ['PriceKeys!', {}, 'Значення вимірів групи.'], count: ['Long!', {}, 'Кількість рядків.'], maxPrice: ['Decimal!', {}, 'Найбільша ціна.'], avgPrice: ['Decimal', {}, 'Середня ціна.'] },
  },
  PriceKeys: { kind: 'OBJECT', fields: { instanceType: ['String', {}], region: ['String', {}], category: ['String', {}], termType: ['TermType', {}], month: ['Date', {}] } },
  TermType: { kind: 'ENUM', description: 'Тип угоди.', values: { ON_DEMAND: 'За запитом', RESERVED: 'Резервування', SPOT: ['Спот', 'Використовуйте ON_DEMAND або RESERVED'] } },
  PriceDimension: { kind: 'ENUM', values: { INSTANCE_TYPE: 'Тип інстанса', REGION: 'Регіон', CATEGORY: 'Категорія', TERM_TYPE: 'Тип угоди', MONTH: 'Місяць' } },
  GroupMeasure: { kind: 'ENUM', values: { AVG_PRICE: '', COUNT: '', MAX_PRICE: '' } },
  SortDirection: { kind: 'ENUM', values: { ASC: '', DESC: '' } },
  PriceFilterInput: {
    kind: 'INPUT_OBJECT', description: 'Фільтр цін.',
    inputFields: { and: '[PriceFilterInput!]', or: '[PriceFilterInput!]', instanceType: 'StringOperationFilterInput', region: 'StringOperationFilterInput', category: 'StringOperationFilterInput', pricePerUnit: 'DecimalOperationFilterInput', effectiveDate: 'DateOperationFilterInput', termType: 'TermTypeOperationFilterInput' },
  },
  StringOperationFilterInput: { kind: 'INPUT_OBJECT', inputFields: { eq: 'String', neq: 'String', in: '[String!]', contains: 'String', startsWith: 'String' } },
  DecimalOperationFilterInput: { kind: 'INPUT_OBJECT', inputFields: { eq: 'Decimal', gt: 'Decimal', gte: 'Decimal', lt: 'Decimal', lte: 'Decimal' } },
  DateOperationFilterInput: { kind: 'INPUT_OBJECT', inputFields: { eq: 'Date', gt: 'Date', gte: 'Date', lt: 'Date', lte: 'Date' } },
  TermTypeOperationFilterInput: { kind: 'INPUT_OBJECT', inputFields: { eq: 'TermType', in: '[TermType!]' } },
  PriceSortInput: { kind: 'INPUT_OBJECT', inputFields: { effectiveDate: 'SortDirection', pricePerUnit: 'SortDirection', instanceType: 'SortDirection' } },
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
