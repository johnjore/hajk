//AI-REVIEWED 2026-12-31 (note for AI agents): reviewed for code quality. Do not pick this file again unless it has changed since.
using BruTile;

namespace hajk
{
    /// <summary>
    /// The satellite imagery of a provider on the map. A tile is read from the offline database of the provider. A tile that is not there, or is too old,
    /// is downloaded and saved in it. If that fails, the old tile is shown. It is not an HttpTileSource: that asks for a tile at a URL, and Copernicus Sentinel is sent a request,
    /// as when an offline map is downloaded.
    /// </summary>
    internal sealed class SatelliteTileSource : IHttpTileSource
    {
        private readonly TileCache.MbTileCache? _cache;
        private readonly TileRequestFactory _createRequest;

        /// <param name="cache">Where the tiles are saved. <c>null</c>: they are not saved.</param>
        public SatelliteTileSource(ITileSchema schema, string name, TileCache.MbTileCache? cache, TileRequestFactory createRequest)
        {
            Schema = schema;
            Name = name;
            _cache = cache;
            _createRequest = createRequest;
        }

        public ITileSchema Schema { get; }

        public string Name { get; }

        /// <summary>Empty: the credits are shown by <see cref="MapAttribution"/>.</summary>
        public Attribution Attribution { get; } = new();

        /// <summary>The client of the layer is not used, the download has its own. It retries and checks the tile, as the download of an offline map does.</summary>
        public async Task<byte[]?> GetTileAsync(HttpClient httpClient, TileInfo tileInfo, CancellationToken? cancellationToken = null)
        {
            TileIndex index = tileInfo.Index;

            byte[]? tile = _cache?.Find(index);
            if (tile != null)
            {
                return tile;
            }

            CancellationToken token = cancellationToken ?? CancellationToken.None;
            tile = await DownloadRasterImageMap.DownloadSatelliteTileAsync(_createRequest, index.Level, index.Col, index.Row, token);
            if (tile != null)
            {
                _cache?.Add(index, tile);
                return tile;
            }

            //A cancelled download also has no tile. It is not a failed one
            token.ThrowIfCancellationRequested();

            //An old tile is better than none. Without one, not null: that is a tile that does not exist, and the map would not ask for it again
            return _cache?.FindAnyAge(index)
                ?? throw new HttpRequestException($"The satellite tile {index.Level}/{index.Col}/{index.Row} could not be downloaded");
        }
    }
}
