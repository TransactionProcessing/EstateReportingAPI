# EstateReportingAPI

## Development HTTPS

The development profile listens on `https://localhost:5011`. HTTP is not enabled on this listener. Kestrel loads its CA-issued server certificate from the `ServiceOptions:KestrelOptions` configuration section through `TransactionProcessing.CertificateDefaults`.

For a password-protected PFX, supply `ServiceOptions:KestrelOptions:Path` and `ServiceOptions:KestrelOptions:Password` through User Secrets locally or the deployment secret provider. For PEM, set `Path` to the full-chain PEM file and `KeyPath` to its separate private key. Mount certificate files read-only and restrict access to the service identity; do not commit certificate files, private keys, or passwords.

Callers must trust the issuing CA root and use the hostname present in the certificate SAN. The SecurityService URL remains on its current transport for this pilot; its HTTPS migration is tracked in [issue #671](https://github.com/TransactionProcessing/EstateReportingAPI/issues/671).

## TLS certificate renewal

Live rotation is controlled by the shared configuration keys
`ServiceOptions:KestrelOptions:ReloadEnabled` and
`ServiceOptions:KestrelOptions:ReloadBeforeExpiry`. The expiry window must be a
positive .NET time span and defaults to one hour in the shared package.

The shared certificate package checks the configured files every five seconds
once the active certificate enters the expiry window. It accepts a valid
replacement with a later expiry and retains the active certificate on failed
loads. New TLS handshakes use the replacement. Existing connections continue
using their established TLS session. TLS session resumption may retain earlier
authentication state.

Renew externally and atomically replace the PFX at the mounted path. For PEM,
switch the directory containing the full chain and matching private key
atomically. In containers, mount the containing directory so file replacement
is visible to the service. If the PFX password changes, the configuration provider must
refresh it in the running process. Environment variables generally require a
restart to change. Monitor reload warnings and certificate expiry.

Rotation applies to Kestrel's shared HTTPS defaults for HTTP/1.1 and HTTP/2.
Explicit endpoint certificates keep their own configuration. HTTP/3 does not
support the callback used for rotation, so use HTTP/1.1 or HTTP/2 for rotating
listeners.

## Transaction report limits

The transaction reporting endpoints use bounded queries:

- Date-range reports accept an inclusive range of at most 30 calendar days.
- Paged reports accept `pageSize` values from 1 to 50; the default is 50, except recent activity, which defaults to 10.
- Transaction mix `topN` accepts values from 1 to 20 and defaults to 5.
- Merchant, operator, and product filter lists accept at most 50 IDs.

Paged responses expose `pagination` with `pageNumber`, `pageSize`, `totalItems`, and `totalPages`. Summary totals cover the complete filtered result set, while detail rows contain only the requested page. Invalid values return HTTP 400 using `ProblemDetails` with a human-readable `detail` value.
