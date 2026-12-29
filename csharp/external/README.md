# Copies of other repositories

`LogForge.StaticLogger` is `src/LogForge.StaticLogger` of https://github.com/jeffadickson/LogForge at commit
7a9765f, unchanged except for `Directory.Build.props`, which holds the settings of LogForge's own. It is a copy, so that
every script that clones and builds the front end keeps working and a build doesn't depend on what lies beside it.
Don't change it here. To update it, copy the folder again and change the commit above.
