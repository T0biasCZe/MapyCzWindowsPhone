using System.Collections.Generic;
using MapRender.Poi;
using MapRender.Search;
using MapyCzWpClientRT.Platform;

namespace MapyCzWpClientRT.Modules.Search
{
    /// <summary>
    /// HTTP half of full-text search (Enter/submit, as opposed to SuggestClient's as-you-type
    /// autocomplete) - builds the request via SearchProtocol, POSTs it the same way PoiModule
    /// already POSTs a lookupbox call (MapyHttpClient.PostFrpc + PoiAggProtocol.ContentType's
    /// "application/x-frpc"), and parses the response. Same graceful-miss contract as every
    /// other client in this app: empty list (never null/throw) on any failure. Runs its HTTP
    /// synchronously - call this off the UI thread.
    /// </summary>
    public static class SearchClient
    {
        /// <summary>Runs a full-text search for `phrase` against the given viewport (the four
        /// corners the map is currently showing - see MapViewTransform's viewport-bounds helper)
        /// and zoom. Returns the parsed result's Items directly (most-relevant first, per
        /// SearchResultItem.Relevance's own doc comment) - the caller only needs status
        /// information in the rare case zero-vs-failure matters, which FetchDetailed exposes.</summary>
        public static List<SearchResultItem> SearchFinal(string phrase, BoundingBox viewport, int zoom)
        {
            SearchResult result = SearchFinalDetailed(phrase, viewport, zoom);
            return result != null ? result.Items : new List<SearchResultItem>();
        }

        /// <summary>Same as SearchFinal but returns the full SearchResult (status/resultCount/
        /// totalCount included) - null on any failure (network, HTTP status, malformed FRPC),
        /// as opposed to SearchFinal's "empty list either way" simplification.</summary>
        public static SearchResult SearchFinalDetailed(string phrase, BoundingBox viewport, int zoom)
        {
            if (string.IsNullOrEmpty(phrase)) return null;

            byte[] req = SearchProtocol.BuildComplexSearch(phrase, viewport, zoom, new SearchOptions());
            byte[] resp = MapyHttpClient.PostFrpc(SearchProtocol.DefaultEndpoint, req);
            if (resp == null) return null;

            try
            {
                return SearchProtocol.ParseSearchResponse(resp);
            }
            catch
            {
                return null;
            }
        }
    }
}
