-- What the term codes mean. The file does not say: the codes are those of the AWS price list, and the twelve main reserved terms
-- are decoded from the data (see the README): two classes x two lengths x three payment options, told apart by the number of SKUs
-- and by the price against the on-demand price of the same SKU. The other twelve reserved codes are in the file but are not
-- decoded (they are not in the Frankfurt products); decoded = false marks them.
CREATE TABLE IF NOT EXISTS hive.demo.terms AS
SELECT * FROM (VALUES
    ('JRTCKXETXF', 'OnDemand', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), true,  'On-demand'),
    ('A429C66SYZ', 'OnDemand', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'On-demand, one SKU with a special price'),
    ('4NA7Y494T4', 'Reserved', 'Standard',    1, 'No Upfront',      true, '1 year, Standard, No Upfront'),
    ('HU7G6KETJZ', 'Reserved', 'Standard',    1, 'Partial Upfront', true, '1 year, Standard, Partial Upfront'),
    ('6QCMYABX3D', 'Reserved', 'Standard',    1, 'All Upfront',     true, '1 year, Standard, All Upfront'),
    ('BPH4J8HBKS', 'Reserved', 'Standard',    3, 'No Upfront',      true, '3 years, Standard, No Upfront'),
    ('38NPMPTW36', 'Reserved', 'Standard',    3, 'Partial Upfront', true, '3 years, Standard, Partial Upfront'),
    ('NQ3QZPMQV9', 'Reserved', 'Standard',    3, 'All Upfront',     true, '3 years, Standard, All Upfront'),
    ('7NE97W5U4E', 'Reserved', 'Convertible', 1, 'No Upfront',      true, '1 year, Convertible, No Upfront'),
    ('CUZHX8X6JH', 'Reserved', 'Convertible', 1, 'Partial Upfront', true, '1 year, Convertible, Partial Upfront'),
    ('VJWZNREJX2', 'Reserved', 'Convertible', 1, 'All Upfront',     true, '1 year, Convertible, All Upfront'),
    ('Z2E3P23VKM', 'Reserved', 'Convertible', 3, 'No Upfront',      true, '3 years, Convertible, No Upfront'),
    ('R5XV2EPZQZ', 'Reserved', 'Convertible', 3, 'Partial Upfront', true, '3 years, Convertible, Partial Upfront'),
    ('MZU6U2429S', 'Reserved', 'Convertible', 3, 'All Upfront',     true, '3 years, Convertible, All Upfront'),
    ('A5N8VPGMRK', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('R6AKCSNU9E', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('JKEYCZ7TXH', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('AHT2P9WVDP', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('PKMSUWYE48', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('6UMEV7DJNR', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('YKSHTEAGQM', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('3RJ4P9STGK', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('DXEJ4EGHUJ', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('CPPW92X9U4', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('CRSZ9MHARF', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded'),
    ('UDM74VY9CQ', 'Reserved', cast(NULL AS varchar), cast(NULL AS integer), cast(NULL AS varchar), false, 'Reserved, not decoded')
) AS t (term_key, term_type, offering_class, lease_years, payment_option, decoded, label)
