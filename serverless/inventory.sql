-- Read-only, aggregate-only source inventory. Run with psql against a restored
-- snapshot or a read-only database role. Never include credentials in output.
\set ON_ERROR_STOP on
BEGIN TRANSACTION READ ONLY;

SELECT 'quoteimages' AS entity, count(*) AS rows FROM public.quoteimages
UNION ALL SELECT 'categories', count(*) FROM public.categories
UNION ALL SELECT 'tags', count(*) FROM public.tags
UNION ALL SELECT 'quoteimagetags', count(*) FROM public.quoteimagetags
UNION ALL SELECT 'textquotes', count(*) FROM public.textquotes
UNION ALL SELECT 'instagramaccounts', count(*) FROM public.instagramaccounts
UNION ALL SELECT 'scheduledposts', count(*) FROM public.scheduledposts
UNION ALL SELECT 'collections', count(*) FROM public.collections
UNION ALL SELECT 'collectionquoteimages', count(*) FROM public.collectionquoteimages
UNION ALL SELECT 'sitebrandings', count(*) FROM public.sitebrandings
ORDER BY entity;

SELECT posted, count(*) AS rows FROM public.scheduledposts GROUP BY posted ORDER BY posted;

SELECT 'missing_scheduled_quote' AS issue, count(*) AS rows
FROM public.scheduledposts p LEFT JOIN public.quoteimages q ON q.id = p.quoteimageid
WHERE q.id IS NULL
UNION ALL
SELECT 'missing_scheduled_account', count(*)
FROM public.scheduledposts p LEFT JOIN public.instagramaccounts a ON a.id = p.instagramaccountid
WHERE a.id IS NULL;

SELECT 'missing_collection_quote' AS issue, count(*) AS rows
FROM public.collectionquoteimages r LEFT JOIN public.quoteimages q ON q.id = r.quoteimagesid
WHERE q.id IS NULL
UNION ALL
SELECT 'missing_collection', count(*)
FROM public.collectionquoteimages r LEFT JOIN public.collections c ON c.id = r.collectionsid
WHERE c.id IS NULL
UNION ALL
SELECT 'missing_tag_quote', count(*)
FROM public.quoteimagetags r LEFT JOIN public.quoteimages q ON q.id = r.quoteimagesid
WHERE q.id IS NULL
UNION ALL
SELECT 'missing_tag', count(*)
FROM public.quoteimagetags r LEFT JOIN public.tags t ON t.id = r.tagsid
WHERE t.id IS NULL;

-- An already-published post without an external ID cannot be assumed safe to
-- republish. Record its count for manual reconciliation, never token values.
SELECT count(*) AS published_without_instagram_media_id
FROM public.scheduledposts
WHERE posted = true AND (instagrammediaid IS NULL OR btrim(instagrammediaid) = '');

COMMIT;
