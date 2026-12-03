### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
PANEFSG001 | Sorting | Error | Sorting type and containing types must be partial
PANEFSG002 | Sorting | Error | Sorting type must specify one concrete projected model
PANEFSG003 | Sorting | Error | Sorting field paths must be unambiguous ignoring case
PANEFSG004 | RepositoryRegistration | Error | Repository types and contracts must be accessible from generated code
PANEFSG005 | ReadDbModelRegistration | Error | Read models must be accessible from generated code
PANEFSG006 | ReadDbModelRegistration | Error | Read models must not be open generic types
PANEFSG007 | EntityConfigurationRegistration | Error | Entity configurations and their entity types must be accessible from generated code
PANEFSG008 | Sorting | Error | Enumeration sorting fields must directly select a public string property of the projected model and provide a display name
PANEFSG009 | Sorting | Error | A projected property can have only one enumeration sorting mapping
