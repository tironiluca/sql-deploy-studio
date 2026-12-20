# Security policy

SQL Deploy Studio can connect to databases and execute changes with the
configured credentials. Use the latest maintained version, restrict access to
trusted users, and follow the [security and deployment guidance](docs/security.md).

## Reporting a vulnerability

Please do not report exploitable vulnerabilities in a public GitHub issue,
pull request or discussion.

If [private vulnerability reporting](https://github.com/tironiluca/sql-deploy-studio/security/advisories/new)
is available, use it to contact the maintainer. If it is unavailable, open a
general issue asking how to contact the maintainer privately, without including
any vulnerability details, proof of concept, credentials or sensitive data.

A private report is most helpful when it contains:

- the affected version or commit and hosting/authentication mode;
- relevant database engine(s), affected actions and expected security boundary;
- minimal reproducible steps using a disposable database and synthetic data;
- the potential impact and any suggested mitigation.

Remove connection strings, access tokens, encryption keys, private SQL and
customer data from logs and screenshots. Do not test against databases or
installations you are not authorized to access.

## Operating safely

- Keep the standalone Windows application on loopback. Treat the private
  browser session link as a credential.
- Configure TLS, authentication, scoped roles and least-privilege database
  accounts for shared hosting. Keep encryption keys and backup passphrases
  separate from source control.
- Review generated migrations and scripts, test on disposable targets, and
  retain a tested recovery plan. Do not assume a dry run makes a change safe.

See [security notes](docs/security.md), [engine compatibility](docs/multi-engine.md)
and [operational best practices](docs/best-practices.md) for known limitations and
configuration details.
