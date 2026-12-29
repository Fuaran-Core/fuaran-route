# Fuaran.Route

Holds every route an application serves as one table of data: a route and its access requirement are the same row, a table in which two rows can match one request is refused before anything is served, and a request is decided before any handler runs.

What this is not: this library is not a web server and not a general web framework. It has no model binding, no OpenAPI description and no arbitrary middleware.

Apache-2.0. See `LICENSE` and `NOTICE`.
