-- Results History feature test (read-only). Run with Results History on (the clock button).
-- Produces 4 result sets -> Result 1..4 tabs.

-- Result 1: one row of every interesting type.
--   Links (click to open the viewer): multi_line, long_text, xml_doc, json_doc, binary_long.
--   Not links: short values, binary_short, NULLs.
SELECT
    42                                                        AS int_col,
    CAST(1234.5678 AS decimal(12,4))                          AS decimal_col,
    CAST(19.99 AS money)                                      AS money_col,
    CAST(1.5E+20 AS float)                                    AS float_col,
    CAST(1 AS bit)                                            AS bit_col,
    CAST('2026-12-02T14:30:15.1234567' AS datetime2)          AS datetime2_col,
    CAST('2026-12-02' AS date)                                AS date_col,
    CAST('14:30:15' AS time)                                  AS time_col,
    SYSDATETIMEOFFSET()                                       AS offset_col,
    NEWID()                                                   AS guid_col,
    N'Short text'                                             AS short_text,
    N'Line one' + NCHAR(13) + NCHAR(10) + N'Line two' + NCHAR(13) + NCHAR(10) + N'Line three'
                                                              AS multi_line,
    REPLICATE(CAST(N'The quick brown fox jumps over the lazy dog. ' AS nvarchar(max)), 40)
                                                              AS long_text,
    CAST(N'<order id="1001"><customer>Contoso</customer><lines><line sku="A1" qty="2"/><line sku="B7" qty="1"/></lines></order>' AS xml)
                                                              AS xml_doc,
    CAST(N'{"order":1001,"customer":"Contoso","lines":[{"sku":"A1","qty":2},{"sku":"B7","qty":1}],"notes":null}' AS json)
                                                              AS json_doc,
    CAST(0x48656C6C6F AS varbinary(10))                       AS binary_short,
    CAST(REPLICATE(CAST('Results History binary test. ' AS varchar(max)), 20) AS varbinary(max))
                                                              AS binary_long,
    CAST(9223372036854775807 AS bigint)                       AS big_id,      -- too many digits for Excel: exports as text
    CAST(NULL AS int)                                         AS null_int,
    CAST(NULL AS nvarchar(20))                                AS null_text,
    CAST(NULL AS xml)                                         AS null_xml;

-- Result 2: XML built with FOR XML (several rows -> one XML value, like a real report query).
SELECT (
    SELECT TOP (25) o.object_id AS [@id], o.name AS [Name], o.type_desc AS [Type], o.create_date AS [Created]
    FROM sys.all_objects AS o
    ORDER BY o.object_id
    FOR XML PATH('Object'), ROOT('Objects'), TYPE
) AS objects_xml;

-- Result 3: 750 rows, for search and the HTML copy caption ("first 500 of 750 rows").
--   Try searching: sp_  (many), password  (a few), TABLE  (case option), a date like 2025-
SELECT TOP (750)
    ROW_NUMBER() OVER (ORDER BY o.object_id)  AS row_no,
    o.object_id,
    o.name,
    o.type_desc,
    o.create_date,
    CASE WHEN o.object_id % 7 = 0 THEN N'note for ' + o.name + NCHAR(10) + N'second line' END AS note
FROM sys.all_objects AS o
ORDER BY o.object_id;

-- Result 4: a JSON array built with FOR JSON.
SELECT (
    SELECT TOP (10) name, type_desc, create_date
    FROM sys.all_objects
    ORDER BY object_id
    FOR JSON PATH
) AS objects_json;
