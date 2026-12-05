### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
PANEF073 | PEfPersistence | Warning | Name write repositories for their aggregate
PANEF074 | PEfPersistence | Warning | Name read repositories for their aggregate
PANEF075 | PEfPersistence | Warning | Place write repositories in their aggregate Write root
PANEF076 | PEfPersistence | Warning | Place read repositories in their aggregate Read root
PANEF077 | PEfPersistence | Warning | Name read model components and files for their model
PANEF078 | PEfPersistence | Warning | Use top-level internal sealed read model components
PANEF079 | PEfPersistence | Warning | Place read model components in the corresponding Application slice
PANEF080 | PEfPersistence | Warning | Place sorting alongside a mapper for the same model
PANEF081 | PEfPersistence | Warning | Use the ReadDbModel suffix
PANEF082 | PEfPersistence | Warning | Place read database models in an aggregate Read DbModels directory
PANEF084 | PEfPersistence | Warning | Place auditable configurations in an aggregate Write root
PANEF085 | PEfPersistence | Warning | Place entity configurations in an aggregate Write root
PANEF086 | PEfPersistence | Warning | Use conventional store names in auditable configurations
PANEF087 | PEfPersistence | Warning | Use conventional store names in entity configurations
PANEF088 | PEfPersistence | Warning | Name and place the read DbContext for its module
PANEF089 | PEfPersistence | Warning | Name and place the write DbContext for its module
PANEF090 | PEfPersistence | Warning | Place migrations and snapshots in Persistence Core Migrations
PANEF091 | PEfPersistence | Warning | Seal concrete repositories
PANEF129 | PEfPersistence | Warning | Reference a public domain MaxLength constant
PANEF130 | PEfPersistence | Warning | Declare bidirectional read database model navigations
PANEF143 | PEfPersistence | Warning | Apply the matching sorter to the returned collection
PANEF145 | PEfPersistence | Warning | Apply the matching mapper to the returned read model
PANEF146 | PEfPersistence | Warning | Use named substring arguments for PostgreSQL ILIKE
PANEF147 | PEfPersistence | Warning | Rely on SQL null semantics for PostgreSQL ILIKE
