// The roles of the demo. The id goes to the server in the header X-Demo-Role; what a role may do is decided on the server
// (demo/pricing/backend/Security/DemoRoles.cs), the client cannot widen it.
export const roles = [
  {
    id: 'finops',
    title: 'FinOps-аналітик',
    description: 'Бачить усе. Типові ліміти шлюзу: до 1000 рядків у відповіді, 1 ГБ сканування на запит.',
  },
  {
    id: 'analyst',
    title: 'Аналітик',
    description: 'SKU у цінах підмінений псевдонімом (маска в SQL): групувати за ним можна, дізнатися справжній SKU — ні.',
  },
  {
    id: 'engineer',
    title: 'Інженер',
    description: 'Бачить лише ціни on-demand і лише актуальні покоління (фільтри рядків на сервері); цін резервувань (зобов’язань) і економії від них не бачить; звіт про економію резервувань закритий.',
  },
  {
    id: 'guest',
    title: 'Гість',
    description: 'Усе, що й інженер, а ще не більше 20 рядків, 20 МБ сканування й 3 запити Athena на запит GraphQL; план виконання не показується.',
  },
];
