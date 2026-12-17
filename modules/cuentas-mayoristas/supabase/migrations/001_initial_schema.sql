-- ============================================================================
-- Sistema de Control de Cuentas Corrientes de Mayoristas
-- Migración inicial: Tablas, Índices, Triggers, RLS, Vistas y Storage
-- ============================================================================

-- 1. Función helper para updated_at (search_path seguro)
create or replace function public.set_updated_at()
returns trigger
language plpgsql
security invoker
set search_path = ''
as $$
begin
  new.updated_at = now();
  return new;
end;
$$;

-- ============================================================================
-- 2. Tabla: configuracion (ajustes del negocio y alertas)
-- ============================================================================
create table if not exists public.configuracion (
  id bigint generated always as identity primary key,
  user_id uuid not null unique default auth.uid() references auth.users(id) on delete cascade,
  nombre_negocio text not null default 'Mi Distribuidora Mayorista',
  moneda text not null default 'ARS',
  simbolo_moneda text not null default '$',
  dias_alerta_mora_default integer not null default 30 check (dias_alerta_mora_default >= 0),
  dias_aviso_cheque integer not null default 3 check (dias_aviso_cheque >= 0),
  intervalo_alerta_minutos integer not null default 15 check (intervalo_alerta_minutos >= 1),
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);

create index if not exists idx_configuracion_user_id on public.configuracion (user_id);

drop trigger if exists trg_configuracion_updated_at on public.configuracion;
create trigger trg_configuracion_updated_at
  before update on public.configuracion
  for each row execute function public.set_updated_at();

-- ============================================================================
-- 3. Tabla: clientes (mayoristas)
-- ============================================================================
create table if not exists public.clientes (
  id bigint generated always as identity primary key,
  user_id uuid not null default auth.uid() references auth.users(id) on delete cascade,
  nombre text not null,
  razon_social text,
  cuit_dni text,
  telefono text,
  email text,
  direccion text,
  limite_credito numeric(14,2) not null default 0 check (limite_credito >= 0),
  dias_alerta_mora integer not null default 30 check (dias_alerta_mora >= 0),
  notas text,
  activo boolean not null default true,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);

create index if not exists idx_clientes_user_id on public.clientes (user_id);
create index if not exists idx_clientes_user_activo on public.clientes (user_id, activo);

drop trigger if exists trg_clientes_updated_at on public.clientes;
create trigger trg_clientes_updated_at
  before update on public.clientes
  for each row execute function public.set_updated_at();

-- ============================================================================
-- 4. Tabla: movimientos (tiques, pagos, notas de crédito, devoluciones, ajustes)
-- ============================================================================
create table if not exists public.movimientos (
  id bigint generated always as identity primary key,
  user_id uuid not null default auth.uid() references auth.users(id) on delete cascade,
  cliente_id bigint not null references public.clientes(id) on delete restrict,
  tipo text not null check (
    tipo in (
      'tique',
      'pago',
      'nota_credito',
      'devolucion',
      'ajuste_debito',
      'ajuste_credito',
      'cheque_rechazado'
    )
  ),
  fecha date not null default current_date,
  monto numeric(14,2) not null check (monto > 0),
  numero_comprobante text,
  medio_pago text check (
    medio_pago is null or medio_pago in ('efectivo', 'cheque', 'transferencia', 'otro')
  ),
  banco text,
  referencia_pago text,
  descripcion text,
  comprobante_path text,
  ia_raw_json jsonb,
  anulado boolean not null default false,
  motivo_anulacion text,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);

create index if not exists idx_movimientos_user_id on public.movimientos (user_id);
create index if not exists idx_movimientos_cliente_fecha on public.movimientos (cliente_id, fecha desc);
create index if not exists idx_movimientos_user_fecha on public.movimientos (user_id, fecha desc);
create index if not exists idx_movimientos_user_tipo on public.movimientos (user_id, tipo) where anulado = false;

drop trigger if exists trg_movimientos_updated_at on public.movimientos;
create trigger trg_movimientos_updated_at
  before update on public.movimientos
  for each row execute function public.set_updated_at();

-- ============================================================================
-- 5. Tabla: tique_items (detalle de productos extraídos de cada tique)
-- ============================================================================
create table if not exists public.tique_items (
  id bigint generated always as identity primary key,
  user_id uuid not null default auth.uid() references auth.users(id) on delete cascade,
  movimiento_id bigint not null references public.movimientos(id) on delete cascade,
  cliente_id bigint not null references public.clientes(id) on delete restrict,
  producto text not null,
  producto_normalizado text not null,
  cantidad numeric(12,3) not null default 1 check (cantidad > 0),
  unidad text not null default 'u',
  precio_unitario numeric(14,2) not null default 0 check (precio_unitario >= 0),
  subtotal numeric(14,2) not null default 0 check (subtotal >= 0),
  created_at timestamptz not null default now()
);

create index if not exists idx_tique_items_user_id on public.tique_items (user_id);
create index if not exists idx_tique_items_movimiento_id on public.tique_items (movimiento_id);
create index if not exists idx_tique_items_cliente_prod on public.tique_items (cliente_id, producto_normalizado);

-- ============================================================================
-- 6. Tabla: cheques (cartera de cheques con vencimientos y estados)
-- ============================================================================
create table if not exists public.cheques (
  id bigint generated always as identity primary key,
  user_id uuid not null default auth.uid() references auth.users(id) on delete cascade,
  cliente_id bigint not null references public.clientes(id) on delete restrict,
  movimiento_pago_id bigint references public.movimientos(id) on delete set null,
  movimiento_rechazo_id bigint references public.movimientos(id) on delete set null,
  numero_cheque text not null,
  banco text not null,
  titular text,
  cuit_librador text,
  tipo_cheque text not null default 'diferido' check (tipo_cheque in ('comun', 'diferido', 'echeq')),
  fecha_emision date not null default current_date,
  fecha_cobro date not null,
  monto numeric(14,2) not null check (monto > 0),
  estado text not null default 'en_cartera' check (
    estado in ('en_cartera', 'depositado', 'cobrado', 'entregado', 'rechazado')
  ),
  observaciones text,
  comprobante_path text,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);

create index if not exists idx_cheques_user_id on public.cheques (user_id);
create index if not exists idx_cheques_cliente_id on public.cheques (cliente_id);
create index if not exists idx_cheques_estado_fecha on public.cheques (user_id, estado, fecha_cobro);
create index if not exists idx_cheques_mov_pago_id on public.cheques (movimiento_pago_id);
create index if not exists idx_cheques_mov_rechazo_id on public.cheques (movimiento_rechazo_id);

drop trigger if exists trg_cheques_updated_at on public.cheques;
create trigger trg_cheques_updated_at
  before update on public.cheques
  for each row execute function public.set_updated_at();

-- ============================================================================
-- 7. Row Level Security (RLS) en todas las tablas expuestas
-- ============================================================================
alter table public.configuracion enable row level security;
alter table public.clientes enable row level security;
alter table public.movimientos enable row level security;
alter table public.tique_items enable row level security;
alter table public.cheques enable row level security;

-- Políticas para configuracion
drop policy if exists "configuracion_select_own" on public.configuracion;
create policy "configuracion_select_own" on public.configuracion
  for select to authenticated using ((select auth.uid()) = user_id);

drop policy if exists "configuracion_insert_own" on public.configuracion;
create policy "configuracion_insert_own" on public.configuracion
  for insert to authenticated with check ((select auth.uid()) = user_id);

drop policy if exists "configuracion_update_own" on public.configuracion;
create policy "configuracion_update_own" on public.configuracion
  for update to authenticated
  using ((select auth.uid()) = user_id)
  with check ((select auth.uid()) = user_id);

drop policy if exists "configuracion_delete_own" on public.configuracion;
create policy "configuracion_delete_own" on public.configuracion
  for delete to authenticated using ((select auth.uid()) = user_id);

-- Políticas para clientes
drop policy if exists "clientes_select_own" on public.clientes;
create policy "clientes_select_own" on public.clientes
  for select to authenticated using ((select auth.uid()) = user_id);

drop policy if exists "clientes_insert_own" on public.clientes;
create policy "clientes_insert_own" on public.clientes
  for insert to authenticated with check ((select auth.uid()) = user_id);

drop policy if exists "clientes_update_own" on public.clientes;
create policy "clientes_update_own" on public.clientes
  for update to authenticated
  using ((select auth.uid()) = user_id)
  with check ((select auth.uid()) = user_id);

drop policy if exists "clientes_delete_own" on public.clientes;
create policy "clientes_delete_own" on public.clientes
  for delete to authenticated using ((select auth.uid()) = user_id);

-- Políticas para movimientos
drop policy if exists "movimientos_select_own" on public.movimientos;
create policy "movimientos_select_own" on public.movimientos
  for select to authenticated using ((select auth.uid()) = user_id);

drop policy if exists "movimientos_insert_own" on public.movimientos;
create policy "movimientos_insert_own" on public.movimientos
  for insert to authenticated with check ((select auth.uid()) = user_id);

drop policy if exists "movimientos_update_own" on public.movimientos;
create policy "movimientos_update_own" on public.movimientos
  for update to authenticated
  using ((select auth.uid()) = user_id)
  with check ((select auth.uid()) = user_id);

drop policy if exists "movimientos_delete_own" on public.movimientos;
create policy "movimientos_delete_own" on public.movimientos
  for delete to authenticated using ((select auth.uid()) = user_id);

-- Políticas para tique_items
drop policy if exists "tique_items_select_own" on public.tique_items;
create policy "tique_items_select_own" on public.tique_items
  for select to authenticated using ((select auth.uid()) = user_id);

drop policy if exists "tique_items_insert_own" on public.tique_items;
create policy "tique_items_insert_own" on public.tique_items
  for insert to authenticated with check ((select auth.uid()) = user_id);

drop policy if exists "tique_items_update_own" on public.tique_items;
create policy "tique_items_update_own" on public.tique_items
  for update to authenticated
  using ((select auth.uid()) = user_id)
  with check ((select auth.uid()) = user_id);

drop policy if exists "tique_items_delete_own" on public.tique_items;
create policy "tique_items_delete_own" on public.tique_items
  for delete to authenticated using ((select auth.uid()) = user_id);

-- Políticas para cheques
drop policy if exists "cheques_select_own" on public.cheques;
create policy "cheques_select_own" on public.cheques
  for select to authenticated using ((select auth.uid()) = user_id);

drop policy if exists "cheques_insert_own" on public.cheques;
create policy "cheques_insert_own" on public.cheques
  for insert to authenticated with check ((select auth.uid()) = user_id);

drop policy if exists "cheques_update_own" on public.cheques;
create policy "cheques_update_own" on public.cheques
  for update to authenticated
  using ((select auth.uid()) = user_id)
  with check ((select auth.uid()) = user_id);

drop policy if exists "cheques_delete_own" on public.cheques;
create policy "cheques_delete_own" on public.cheques
  for delete to authenticated using ((select auth.uid()) = user_id);

-- ============================================================================
-- 8. Vistas con security_invoker = true (respetan RLS estrictamente)
-- ============================================================================
create or replace view public.v_clientes_resumen
with (security_invoker = true) as
with agg as (
  select
    m.cliente_id,
    coalesce(sum(
      case
        when m.tipo in ('tique', 'ajuste_debito', 'cheque_rechazado') then m.monto
        when m.tipo in ('pago', 'nota_credito', 'devolucion', 'ajuste_credito') then -m.monto
        else 0
      end
    ), 0)::numeric(14,2) as saldo_actual,
    coalesce(sum(case when m.tipo = 'tique' then m.monto else 0 end), 0)::numeric(14,2) as total_facturado,
    coalesce(sum(case when m.tipo = 'pago' then m.monto else 0 end), 0)::numeric(14,2) as total_pagado,
    count(*) filter (where m.tipo = 'tique') as cantidad_tiques,
    max(m.fecha) filter (where m.tipo = 'tique') as ultima_compra_fecha,
    max(m.fecha) filter (where m.tipo = 'pago') as ultimo_pago_fecha,
    min(m.fecha) filter (where m.tipo in ('tique', 'ajuste_debito', 'cheque_rechazado')) as primer_cargo_fecha
  from public.movimientos m
  where m.anulado = false
  group by m.cliente_id
)
select
  c.id,
  c.user_id,
  c.nombre,
  c.razon_social,
  c.cuit_dni,
  c.telefono,
  c.email,
  c.direccion,
  c.limite_credito,
  c.dias_alerta_mora,
  c.notas,
  c.activo,
  c.created_at,
  coalesce(a.saldo_actual, 0)::numeric(14,2) as saldo_actual,
  coalesce(a.total_facturado, 0)::numeric(14,2) as total_facturado,
  coalesce(a.total_pagado, 0)::numeric(14,2) as total_pagado,
  coalesce(a.cantidad_tiques, 0)::bigint as cantidad_tiques,
  a.ultima_compra_fecha,
  a.ultimo_pago_fecha,
  case
    when coalesce(a.saldo_actual, 0) <= 0 then 0
    when a.ultimo_pago_fecha is not null then greatest(0, (current_date - a.ultimo_pago_fecha))
    when a.primer_cargo_fecha is not null then greatest(0, (current_date - a.primer_cargo_fecha))
    else 0
  end::integer as dias_sin_pagar,
  (c.limite_credito > 0 and coalesce(a.saldo_actual, 0) > c.limite_credito) as excede_limite,
  (
    coalesce(a.saldo_actual, 0) > 0
    and c.dias_alerta_mora > 0
    and (
      case
        when a.ultimo_pago_fecha is not null then greatest(0, (current_date - a.ultimo_pago_fecha))
        when a.primer_cargo_fecha is not null then greatest(0, (current_date - a.primer_cargo_fecha))
        else 0
      end
    ) >= c.dias_alerta_mora
  ) as en_mora
from public.clientes c
left join agg a on a.cliente_id = c.id;

create or replace view public.v_productos_por_cliente
with (security_invoker = true) as
select
  ti.user_id,
  ti.cliente_id,
  c.nombre as cliente_nombre,
  ti.producto_normalizado,
  max(ti.producto) as producto_display,
  sum(ti.cantidad)::numeric(14,3) as cantidad_total,
  sum(ti.subtotal)::numeric(14,2) as monto_total,
  count(distinct ti.movimiento_id)::bigint as veces_comprado,
  max(m.fecha) as ultima_compra,
  (array_agg(ti.precio_unitario order by m.fecha desc, ti.id desc))[1]::numeric(14,2) as ultimo_precio
from public.tique_items ti
join public.movimientos m on m.id = ti.movimiento_id
join public.clientes c on c.id = ti.cliente_id
where m.anulado = false
group by ti.user_id, ti.cliente_id, c.nombre, ti.producto_normalizado;

-- Permisos explícitos para Data API
grant usage on schema public to authenticated;
grant select, insert, update, delete on public.configuracion to authenticated;
grant select, insert, update, delete on public.clientes to authenticated;
grant select, insert, update, delete on public.movimientos to authenticated;
grant select, insert, update, delete on public.tique_items to authenticated;
grant select, insert, update, delete on public.cheques to authenticated;
grant select on public.v_clientes_resumen to authenticated;
grant select on public.v_productos_por_cliente to authenticated;

-- ============================================================================
-- 9. Storage Bucket privado para fotos de tiques y comprobantes
-- ============================================================================
insert into storage.buckets (id, name, public, file_size_limit, allowed_mime_types)
values (
  'comprobantes',
  'comprobantes',
  false,
  10485760,
  array['image/jpeg', 'image/png', 'image/webp', 'image/heic', 'application/pdf']
)
on conflict (id) do nothing;

-- Storage RLS (INSERT + SELECT + UPDATE + DELETE para soportar upsert y preview)
drop policy if exists "comprobantes_select_own" on storage.objects;
create policy "comprobantes_select_own" on storage.objects
  for select to authenticated
  using (
    bucket_id = 'comprobantes'
    and (storage.foldername(name))[1] = (select auth.uid())::text
  );

drop policy if exists "comprobantes_insert_own" on storage.objects;
create policy "comprobantes_insert_own" on storage.objects
  for insert to authenticated
  with check (
    bucket_id = 'comprobantes'
    and (storage.foldername(name))[1] = (select auth.uid())::text
  );

drop policy if exists "comprobantes_update_own" on storage.objects;
create policy "comprobantes_update_own" on storage.objects
  for update to authenticated
  using (
    bucket_id = 'comprobantes'
    and (storage.foldername(name))[1] = (select auth.uid())::text
  )
  with check (
    bucket_id = 'comprobantes'
    and (storage.foldername(name))[1] = (select auth.uid())::text
  );

drop policy if exists "comprobantes_delete_own" on storage.objects;
create policy "comprobantes_delete_own" on storage.objects
  for delete to authenticated
  using (
    bucket_id = 'comprobantes'
    and (storage.foldername(name))[1] = (select auth.uid())::text
  );
