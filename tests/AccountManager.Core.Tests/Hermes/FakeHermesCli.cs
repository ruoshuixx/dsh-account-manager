namespace AccountManager.Tests;

internal static class FakeHermesCli
{
    public static string Create(string directory)
    {
        var cli = Path.Combine(directory, "hermes");
        File.WriteAllText(cli, """
            #!/usr/bin/env python3
            import hashlib, json, os, re, sys
            from pathlib import Path

            home = Path(os.environ['HERMES_HOME'])
            config_path, env_path = home / 'config.yaml', home / '.env'
            _, group, command, *args = sys.argv
            if group == '--run-module' and command == 'code':
                if not (home / 'online.json').exists():
                    sys.exit(1)
                print('HERMES_CODEX_MODELS=' + (home / 'online.json').read_text())
                sys.exit(0)
            assert group == 'config'
            if command in ('path', 'env-path'):
                path = config_path if command == 'path' else env_path
                print(path if not (home / 'wrong-path').exists() else home / 'elsewhere' / path.name)
                sys.exit(0)

            config = json.loads(config_path.read_text()) if config_path.exists() else {}
            env = dict(line.split('=', 1) for line in env_path.read_text().splitlines()) if env_path.exists() else {}
            key = args[0]
            path = [part.replace(r'\.', '.') for part in re.split(r'(?<!\\)\.', key)]
            is_env = len(path) == 1 and key.endswith('_API_KEY')
            if command == 'get':
                assert args[1:] == ['--json', '--raw']
                value = env[key] if is_env else config[path[0]][path[1]][path[2]]
                if not is_env and isinstance(value, str) and value.startswith('${'):
                    value = env.get(value[2:-1], value)
                print(json.dumps(value))
                sys.exit(0)

            with (home / 'writes').open('a') as log:
                log.write(f'{command} {key}\n')
            if (home / 'ignore-writes').exists():
                sys.exit(0)
            if command == 'unset':
                assert len(args) == 1
                if is_env:
                    del env[key]
                else:
                    del config[path[0]][path[1]]
            elif command == 'set':
                value = args[-1]
                if is_env:
                    assert args[1] == '--'
                    env[key] = value
                elif len(path) == 2:
                    assert len(args) == 2
                    config.setdefault(path[0], {})[path[1]] = json.loads(value)
                else:
                    assert args[1] == '--' and path[2] == 'api_key'
                    if value.isdecimal():
                        value = int(value)
                    elif not value.startswith('${'):
                        slug = re.sub(r'[^A-Z0-9]+', '_', path[1].upper()).strip('_')
                        digest = hashlib.sha256(path[1].encode()).hexdigest()[:8].upper()
                        variable = f'HERMES_PROVIDER_{slug}_{digest}_API_KEY'
                        env[variable] = value
                        value = '${' + variable + '}'
                    config[path[0]][path[1]][path[2]] = value
            else:
                sys.exit(2)
            config_path.write_text(json.dumps(config))
            env_path.write_text(''.join(f'{k}={v}\n' for k, v in env.items()))
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return cli;
    }
}
