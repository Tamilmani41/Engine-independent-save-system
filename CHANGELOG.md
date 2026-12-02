# Changelog

## V2

- Added fixed, zero-based save-slot management through `SaveManagementService`.
- Added mandatory, retryable initialization and per-slot, in-process synchronization.
- Added separate gameplay and metadata files, immutable operation results, and partial-success diagnostics.
- Added slot listing, occupancy queries, orphaned-metadata cleanup during initialization, and deterministic timestamps via `TimeProvider`.
- Added V2 validation, lifecycle, partial-failure, concurrency, and metadata tests.

## V1

- Added engine-independent save models, validation, JSON serialization, `SaveService`, and file storage.
- Added strict JSON policy, save version validation, file-size limits, safe temporary-file replacement, and cancellation support.
