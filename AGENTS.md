# DB Monitor development instructions

- Product ownership belongs to 四川长虹佳华信息产品有限责任公司. Preserve NOTICE.txt; this source publication does not grant an open-source license.
- This is a sanitized source snapshot. Never commit credentials, private keys, certificates containing private keys, tokens, real environment inventories, monitoring databases or captured customer SQL/logs. Keep local data in ignored directories and use synthetic fixtures.
- Follow docs/versioning.md and CHANGELOG.md. Unfinished changes stay under the unreleased section. Keep media, component and documentation versions distinct. The next unused formal mainline delivery is 1.2.6; publishing this snapshot does not consume it.
- For manual revisions follow section 7 of docs/versioning.md, docs/manual-history.md and docs/templates/manual-revision-record.md. Preserve frozen versions and record actual changed chapters, customer actions and validation limits. Do not describe a documentation revision as a software upgrade.
- Internal frozen media and deployment records are intentionally absent. Do not recreate an old release number from this source snapshot or fabricate historical verification results. Future releases require complete actual validation.
- Preserve customer configuration, data, service identities, credentials and licensing installation identity during upgrades. Keep actual deployment status separate from release status.
- Use .NET SDK specified in global.json. Run relevant checks under tests using synthetic data. Do not run load tools against a real database without explicit authorization.
