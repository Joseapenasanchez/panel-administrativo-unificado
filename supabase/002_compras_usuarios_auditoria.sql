-- ============================================================================
-- Panel Administrativo Unificado v2.1.0
-- Migración 002:
--   1. Configuración global (sistema_config)
--   2. Usuarios y Claves Internos con bcrypt pgcrypto (sistema_usuarios + RPCs seguras)
--   3. Historial de Auditoría / Bitácora (sistema_auditoria_logs)
--   4. Compras y Proveedores con imputación por Sucursal (compras_sucursales,
--      compras_proveedores, compras_comprobantes, compras_items, compras_pagos)
-- ============================================================================

create extension if not exists pgcrypto;

-- ============================================================================
-- 1. CONFIGURACIÓN GLOBAL DEL SISTEMA
-- ============================================================================
create table if not exists public.sistema_config (
  clave text primary key,
  valor text,
  updated_at timestamptz not null default now()
);

-- ============================================================================
-- 2. USUARIOS Y CLAVES INTERNOS
-- ============================================================================
create table if not exists public.sistema_usuarios (
  id uuid primary key default gen_random_uuid(),
  username text not null unique,
  nombre_completo text not null,
  password_hash text not null,
  rol text not null default 'operador' check (rol in ('admin', 'operador', 'consulta')),
  modulos_permitidos text[] not null default array[
    'hub',
    'tesoreria',
    'frigorifico-cuentas',
    'auditoria-frigorifico',
    'cuentas-mayoristas',
    'compras-proveedores',
    'empleados',
    'interpases',
    'auditoria-sistema'
  ],
  activo boolean not null default true,
  ultimo_acceso timestamptz,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);

create index if not exists idx_sistema_usuarios_activo on public.sistema_usuarios (activo, username);

drop trigger if exists trg_sistema_usuarios_updated_at on public.sistema_usuarios;
create trigger trg_sistema_usuarios_updated_at
  before update on public.sistema_usuarios
  for each row execute function public.set_updated_at();

-- Vista segura sin password_hash
create or replace view public.sistema_usuarios_public
with (security_invoker = true)
as
select
  id,
  username,
  nombre_completo,
  rol,
  modulos_permitidos,
  activo,
  ultimo_acceso,
  created_at
from public.sistema_usuarios;

-- Usuario Administrador inicial (admin / admin123) si no existe ningún usuario
insert into public.sistema_usuarios (username, nombre_completo, password_hash, rol, modulos_permitidos, activo)
values (
  'admin',
  'Administrador General',
  extensions.crypt('admin123', extensions.gen_salt('bf')),
  'admin',
  array[
    'hub',
    'tesoreria',
    'frigorifico-cuentas',
    'auditoria-frigorifico',
    'cuentas-mayoristas',
    'compras-proveedores',
    'empleados',
    'interpases',
    'auditoria-sistema'
  ],
  true
)
on conflict (username) do nothing;

-- ============================================================================
-- 3. HISTORIAL DE AUDITORÍA (BITÁCORA DE ACCIONES)
-- ============================================================================
create table if not exists public.sistema_auditoria_logs (
  id uuid primary key default gen_random_uuid(),
  created_at timestamptz not null default now(),
  usuario_id uuid references public.sistema_usuarios(id) on delete set null,
  usuario_nombre text not null,
  usuario_username text,
  modulo text not null,
  accion text not null,
  entidad text not null,
  detalle text,
  datos_extra jsonb
);

create index if not exists idx_auditoria_created_at on public.sistema_auditoria_logs (created_at desc);
create index if not exists idx_auditoria_modulo_created on public.sistema_auditoria_logs (modulo, created_at desc);
create index if not exists idx_auditoria_usuario_created on public.sistema_auditoria_logs (usuario_username, created_at desc);

-- Función RPC de login interno (verifica hash con pgcrypto y registra en auditoría)
create or replace function public.autenticar_usuario_interno(p_username text, p_password text)
returns jsonb
language plpgsql
security definer
set search_path = public, extensions
as $$
declare
  v_user public.sistema_usuarios%rowtype;
begin
  select *
  into v_user
  from public.sistema_usuarios
  where lower(username) = lower(trim(p_username))
    and activo = true
  limit 1;

  if not found then
    return jsonb_build_object('ok', false, 'error', 'Usuario no encontrado o inactivo.');
  end if;

  if v_user.password_hash <> extensions.crypt(p_password, v_user.password_hash) then
    insert into public.sistema_auditoria_logs (usuario_id, usuario_nombre, usuario_username, modulo, accion, entidad, detalle)
    values (v_user.id, v_user.nombre_completo, v_user.username, 'Sistema', 'LOGIN_FALLIDO', 'Sesión', 'Intento de acceso con clave incorrecta');
    return jsonb_build_object('ok', false, 'error', 'Contraseña incorrecta.');
  end if;

  update public.sistema_usuarios
  set ultimo_acceso = now()
  where id = v_user.id;

  insert into public.sistema_auditoria_logs (usuario_id, usuario_nombre, usuario_username, modulo, accion, entidad, detalle)
  values (v_user.id, v_user.nombre_completo, v_user.username, 'Sistema', 'LOGIN', 'Sesión', 'Inicio de sesión en Panel Administrativo');

  return jsonb_build_object(
    'ok', true,
    'user', jsonb_build_object(
      'id', v_user.id,
      'username', v_user.username,
      'nombre_completo', v_user.nombre_completo,
      'rol', v_user.rol,
      'modulos_permitidos', v_user.modulos_permitidos
    )
  );
end;
$$;

-- Función RPC para crear o editar usuarios internos (hasheando contraseña si se provee)
create or replace function public.guardar_usuario_interno(
  p_id uuid,
  p_username text,
  p_nombre_completo text,
  p_password text,
  p_rol text,
  p_modulos text[],
  p_activo boolean,
  p_actor_nombre text
)
returns jsonb
language plpgsql
security definer
set search_path = public, extensions
as $$
declare
  v_id uuid;
  v_clean_user text := lower(trim(p_username));
begin
  if v_clean_user = '' or trim(p_nombre_completo) = '' then
    return jsonb_build_object('ok', false, 'error', 'Usuario y nombre completo son obligatorios.');
  end if;

  if p_id is null then
    if p_password is null or length(trim(p_password)) < 4 then
      return jsonb_build_object('ok', false, 'error', 'La clave debe tener al menos 4 caracteres.');
    end if;
    insert into public.sistema_usuarios (username, nombre_completo, password_hash, rol, modulos_permitidos, activo)
    values (
      v_clean_user,
      trim(p_nombre_completo),
      extensions.crypt(trim(p_password), extensions.gen_salt('bf')),
      coalesce(p_rol, 'operador'),
      p_modulos,
      coalesce(p_activo, true)
    )
    returning id into v_id;

    insert into public.sistema_auditoria_logs (usuario_nombre, modulo, accion, entidad, detalle)
    values (coalesce(p_actor_nombre, 'Administrador'), 'Usuarios', 'ALTA', 'Usuario ' || v_clean_user, 'Creación de usuario interno (' || coalesce(p_rol, 'operador') || ')');
  else
    update public.sistema_usuarios
    set
      username = v_clean_user,
      nombre_completo = trim(p_nombre_completo),
      rol = coalesce(p_rol, rol),
      modulos_permitidos = coalesce(p_modulos, modulos_permitidos),
      activo = coalesce(p_activo, activo),
      password_hash = case
        when p_password is not null and length(trim(p_password)) >= 4
        then extensions.crypt(trim(p_password), extensions.gen_salt('bf'))
        else password_hash
      end
    where id = p_id
    returning id into v_id;

    insert into public.sistema_auditoria_logs (usuario_nombre, modulo, accion, entidad, detalle)
    values (coalesce(p_actor_nombre, 'Administrador'), 'Usuarios', 'EDICIÓN', 'Usuario ' || v_clean_user, 'Actualización de permisos/datos de usuario');
  end if;

  return jsonb_build_object('ok', true, 'id', v_id);
end;
$$;

-- ============================================================================
-- 4. MÓDULO COMPRAS Y PROVEEDORES CON IMPUTACIÓN POR SUCURSAL
-- ============================================================================
create table if not exists public.compras_sucursales (
  id uuid primary key default gen_random_uuid(),
  nombre text not null unique,
  codigo text,
  activa boolean not null default true,
  created_at timestamptz not null default now()
);

insert into public.compras_sucursales (nombre, codigo)
values
  ('Casa Central / Administración', 'CENTRAL'),
  ('Frigorífico / Planta', 'FRIGO'),
  ('Sucursal 1', 'SUC-01'),
  ('Sucursal 2', 'SUC-02'),
  ('Sucursal 3', 'SUC-03'),
  ('Logística y Reparto', 'REPARTO')
on conflict (nombre) do nothing;

create table if not exists public.compras_proveedores (
  id uuid primary key default gen_random_uuid(),
  nombre text not null,
  razon_social text,
  cuit text,
  rubro_principal text not null default 'Mercadería',
  telefono text,
  email text,
  direccion text,
  cbu_alias text,
  notas text,
  activo boolean not null default true,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);

create index if not exists idx_compras_proveedores_activo on public.compras_proveedores (activo, nombre);

drop trigger if exists trg_compras_proveedores_updated_at on public.compras_proveedores;
create trigger trg_compras_proveedores_updated_at
  before update on public.compras_proveedores
  for each row execute function public.set_updated_at();

create table if not exists public.compras_comprobantes (
  id uuid primary key default gen_random_uuid(),
  numero_interno bigint generated by default as identity unique,
  proveedor_id uuid not null references public.compras_proveedores(id) on delete restrict,
  sucursal_id uuid not null references public.compras_sucursales(id) on delete restrict,
  sucursal_nombre text not null,
  fecha date not null default current_date,
  fecha_vencimiento date,
  tipo_comprobante text not null default 'Factura A',
  numero_comprobante text,
  rubro text not null default 'Mercadería',
  detalle text not null,
  monto_total numeric(14, 2) not null check (monto_total > 0),
  condicion_pago text not null default 'cuenta_corriente' check (condicion_pago in ('contado', 'cuenta_corriente')),
  estado text not null default 'activa' check (estado in ('activa', 'anulada')),
  creado_por text,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);

create index if not exists idx_compras_comp_fecha on public.compras_comprobantes (fecha desc, estado);
create index if not exists idx_compras_comp_sucursal on public.compras_comprobantes (sucursal_id, fecha desc);
create index if not exists idx_compras_comp_proveedor on public.compras_comprobantes (proveedor_id, fecha desc);

drop trigger if exists trg_compras_comp_updated_at on public.compras_comprobantes;
create trigger trg_compras_comp_updated_at
  before update on public.compras_comprobantes
  for each row execute function public.set_updated_at();

create table if not exists public.compras_items (
  id uuid primary key default gen_random_uuid(),
  compra_id uuid not null references public.compras_comprobantes(id) on delete cascade,
  descripcion text not null,
  rubro_item text,
  cantidad numeric(12, 3) not null default 1 check (cantidad > 0),
  unidad text not null default 'u',
  precio_unitario numeric(14, 2) not null default 0 check (precio_unitario >= 0),
  subtotal numeric(14, 2) not null default 0 check (subtotal >= 0)
);

create index if not exists idx_compras_items_compra on public.compras_items (compra_id);

create table if not exists public.compras_pagos (
  id uuid primary key default gen_random_uuid(),
  numero_recibo bigint generated by default as identity unique,
  proveedor_id uuid not null references public.compras_proveedores(id) on delete restrict,
  sucursal_id uuid references public.compras_sucursales(id) on delete set null,
  compra_id uuid references public.compras_comprobantes(id) on delete set null,
  fecha date not null default current_date,
  medio_pago text not null default 'transferencia' check (medio_pago in ('efectivo', 'transferencia', 'cheque', 'otro')),
  monto numeric(14, 2) not null check (monto > 0),
  referencia text,
  observaciones text,
  estado text not null default 'aplicado' check (estado in ('aplicado', 'anulado')),
  creado_por text,
  created_at timestamptz not null default now()
);

create index if not exists idx_compras_pagos_prov on public.compras_pagos (proveedor_id, fecha desc);

-- Vista de saldos por proveedor
create or replace view public.compras_proveedores_saldos
with (security_invoker = true)
as
select
  pr.id,
  pr.nombre,
  pr.razon_social,
  pr.cuit,
  pr.rubro_principal,
  pr.telefono,
  pr.email,
  pr.direccion,
  pr.cbu_alias,
  pr.notas,
  pr.activo,
  coalesce(c.total_compras, 0)::numeric(14, 2) as total_compras,
  coalesce(p.total_pagos, 0)::numeric(14, 2) as total_pagos,
  (coalesce(c.total_compras, 0) - coalesce(p.total_pagos, 0))::numeric(14, 2) as saldo_pendiente,
  c.ultima_compra
from public.compras_proveedores pr
left join (
  select
    proveedor_id,
    sum(case when tipo_comprobante = 'Nota de Crédito' then -monto_total else monto_total end) as total_compras,
    max(fecha) as ultima_compra
  from public.compras_comprobantes
  where estado = 'activa'
  group by proveedor_id
) c on c.proveedor_id = pr.id
left join (
  select
    proveedor_id,
    sum(monto) as total_pagos
  from public.compras_pagos
  where estado = 'aplicado'
  group by proveedor_id
) p on p.proveedor_id = pr.id;

-- ============================================================================
-- RLS, PERMISOS DATA API Y REALTIME
-- ============================================================================
do $$
declare
  tbl text;
begin
  foreach tbl in array array[
    'sistema_config',
    'sistema_auditoria_logs',
    'compras_sucursales',
    'compras_proveedores',
    'compras_comprobantes',
    'compras_items',
    'compras_pagos'
  ] loop
    execute format('alter table public.%I enable row level security', tbl);
    execute format('drop policy if exists "desktop_full_access_%s" on public.%I', tbl, tbl);
    execute format(
      'create policy "desktop_full_access_%s" on public.%I for all to anon, authenticated using (true) with check (true)',
      tbl, tbl
    );
    if not exists (
      select 1
      from pg_publication_tables
      where pubname = 'supabase_realtime'
        and schemaname = 'public'
        and tablename = tbl
    ) then
      execute format('alter publication supabase_realtime add table public.%I', tbl);
    end if;
  end loop;
end $$;

-- RLS estricto para sistema_usuarios: solo lectura mediante funciones RPC o vista sin password_hash
alter table public.sistema_usuarios enable row level security;
drop policy if exists "desktop_read_usuarios" on public.sistema_usuarios;
create policy "desktop_read_usuarios" on public.sistema_usuarios for select to anon, authenticated using (true);
revoke select (password_hash) on public.sistema_usuarios from anon, authenticated;

grant select on public.sistema_usuarios_public to anon, authenticated;
grant select on public.compras_proveedores_saldos to anon, authenticated;
grant select, insert, update, delete on public.sistema_config, public.sistema_auditoria_logs, public.compras_sucursales, public.compras_proveedores, public.compras_comprobantes, public.compras_items, public.compras_pagos to anon, authenticated;
grant usage, select on all sequences in schema public to anon, authenticated;
grant execute on function public.autenticar_usuario_interno(text, text) to anon, authenticated;
grant execute on function public.guardar_usuario_interno(uuid, text, text, text, text, text[], boolean, text) to anon, authenticated;
