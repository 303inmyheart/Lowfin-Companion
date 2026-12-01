# Series playback preferences

Lowfin can stop autoplay before crossing a season boundary for selected series. The default is off. This affects Lowfin's automatic transitions only; manual Next remains possible and other Jellyfin clients are unchanged.

Companion advertises the `seriesPlayback` capability. `GET /Lowfin/Companion/v1/series/{seriesId}/playback` returns `revision` and `stopAtSeasonEnd`. `PUT` accepts `expectedRevision` and `stopAtSeasonEnd` and returns the new state. Both routes require Jellyfin user authentication and visibility of the requested series. Updates with a stale revision return HTTP 409. API keys without user context cannot select another user.

Preferences are stored atomically per user and series in the existing Companion store. They do not own resume positions, change completion rules or write Jellyfin watched/progress data. Lowfin keeps its last confirmed preference for temporary server outages and uses a local account-scoped fallback with older/absent plugins.
