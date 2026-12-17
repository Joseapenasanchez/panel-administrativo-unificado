-- ============================================================================
-- Migración 002: Acceso Compartido en Tiempo Real entre Todas las PCs del Equipo
-- NO borra ni modifica ningún dato existente (solo agrega equipo_autorizado
-- y actualiza políticas RLS para que todas las PCs autorizadas vean y
-- sincronicen los mismos clientes, tiques, pagos, cheques y fotos).
-- ============================================================================

-- 1. Esquema privado (no expuesto en Data API) para función helper de autorización
create schema if not exists private;
revoke all on schema private from public;
grant usage on schema private to authenticated;

-- 2. Tabla de cuentas autorizadas del negocio (equipo)
create table if not exists public.equipo_autorizado (
  id bigint generated always as identity primary key,
  user_id uuid unique references auth.users(id) on delete cascade,
  email text not null unique,
  rol text not null default 'miembro' check (rol in ('admin', 'miembro')),
  activo boolean not null default true,
  created_at timestamptz not null default now()
);

create index if not exists idx_equipo_autorizado_user_id on public.equipo_autorizado (user_id);
create index if not exists idx_equipo_autorizado_email on public.equipo_autorizado (lower(email));

alter table public.equipo_autorizado enable row level security;

-- Registrar automáticamente todas las cuentas actuales del proyecto
insert into public.equipo_autorizado (user_id, email, rol, activo)
select
  u.id,
  lower(trim(u.email)),
  case when lower(trim(u.email)) = 'tvmignani@gmail.com' then 'admin' else 'miembro' end,
  true
from auth.users u
where u.email is not null
on conflict (email) do update
  set user_id = excluded.user_id,
      activo = true;

-- 3. Función segura para verificar si el usuario autenticado pertenece al equipo
create or replace function private.is_authorized_member()
returns boolean
language sql
stable
security definer
set search_path = ''
as $$
  select exists (
    select 1
    from public.equipo_autorizado ea
    where ea.activo = true
      and (
        ea.user_id = (select auth.uid())
        or lower(ea.email) = lower(coalesce((select auth.jwt() ->> 'email'), ''))
      )
  );
$$;

revoke all on function private.is_authorized_member() from public, anon;
grant execute on function private.is_authorized_member() to authenticated;

-- 4. Políticas RLS para equipo_autorizado (solo miembros autorizados pueden ver/agregar equipo)
drop policy if exists "equipo_select_authorized" on public.equipo_autorizado;
create policy "equipo_select_authorized" on public.equipo_autorizado
  for select to authenticated using ((select private.is_authorized_member()));

drop policy if exists "equipo_insert_authorized" on public.equipo_autorizado;
create policy "equipo_insert_authorized" on public.equipo_autorizado
  for insert to authenticated with check ((select private.is_authorized_member()));

drop policy if exists "equipo_update_authorized" on public.equipo_autorizado;
create policy "equipo_update_authorized" on public.equipo_autorizado
  for update to authenticated
  using ((select private.is_authorized_member()))
  with check ((select private.is_authorized_member()));

drop policy if exists "equipo_delete_authorized" on public.equipo_autorizado;
create policy "equipo_delete_authorized" on public.equipo_autorizado
  for delete to authenticated using ((select private.is_authorized_member()));

grant select, insert, update, delete on public.equipo_autorizado to authenticated;

-- 5. Actualizar RLS de tablas operativas para compartir datos en tiempo real entre el equipo
-- CLIENTES
drop policy if exists "clientes_select_own" on public.clientes;
drop policy if exists "clientes_insert_own" on public.clientes;
drop policy if exists "clientes_update_own" on public.clientes;
drop policy if exists "clientes_delete_own" on public.clientes;

create policy "clientes_select_own" on public.clientes
  for select to authenticated using ((select private.is_authorized_member()));
create policy "clientes_insert_own" on public.clientes
  for insert to authenticated with check ((select private.is_authorized_member()));
create policy "clientes_update_own" on public.clientes
  for update to authenticated
  using ((select private.is_authorized_member()))
  with check ((select private.is_authorized_member()));
create policy "clientes_delete_own" on public.clientes
  for delete to authenticated using ((select private.is_authorized_member()));

-- MOVIMIENTOS
drop policy if exists "movimientos_select_own" on public.movimientos;
drop policy if exists "movimientos_insert_own" on public.movimientos;
drop policy if exists "movimientos_update_own" on public.movimientos;
drop policy if exists "movimientos_delete_own" on public.movimientos;

create policy "movimientos_select_own" on public.movimientos
  for select to authenticated using ((select private.is_authorized_member()));
create policy "movimientos_insert_own" on public.movimientos
  for insert to authenticated with check ((select private.is_authorized_member()));
create policy "movimientos_update_own" on public.movimientos
  for update to authenticated
  using ((select private.is_authorized_member()))
  with check ((select private.is_authorized_member()));
create policy "movimientos_delete_own" on public.movimientos
  for delete to authenticated using ((select private.is_authorized_member()));

-- TIQUE_ITEMS
drop policy if exists "tique_items_select_own" on public.tique_items;
drop policy if exists "tique_items_insert_own" on public.tique_items;
drop policy if exists "tique_items_update_own" on public.tique_items;
drop policy if exists "tique_items_delete_own" on public.tique_items;

create policy "tique_items_select_own" on public.tique_items
  for select to authenticated using ((select private.is_authorized_member()));
create policy "tique_items_insert_own" on public.tique_items
  for insert to authenticated with check ((select private.is_authorized_member()));
create policy "tique_items_update_own" on public.tique_items
  for update to authenticated
  using ((select private.is_authorized_member()))
  with check ((select private.is_authorized_member()));
create policy "tique_items_delete_own" on public.tique_items
  for delete to authenticated using ((select private.is_authorized_member()));

-- CHEQUES
drop policy if exists "cheques_select_own" on public.cheques;
drop policy if exists "cheques_insert_own" on public.cheques;
drop policy if exists "cheques_update_own" on public.cheques;
drop policy if exists "cheques_delete_own" on public.cheques;

create policy "cheques_select_own" on public.cheques
  for select to authenticated using ((select private.is_authorized_member()));
create policy "cheques_insert_own" on public.cheques
  for insert to authenticated with check ((select private.is_authorized_member()));
create policy "cheques_update_own" on public.cheques
  for update to authenticated
  using ((select private.is_authorized_member()))
  with check ((select private.is_authorized_member()));
create policy "cheques_delete_own" on public.cheques
  for delete to authenticated using ((select private.is_authorized_member()));

-- 6. Storage RLS (comprobantes): permitir que todo el equipo vea/suba fotos de tiques y pagos
drop policy if exists "comprobantes_select_own" on storage.objects;
drop policy if exists "comprobantes_insert_own" on storage.objects;
drop policy if exists "comprobantes_update_own" on storage.objects;
drop policy if exists "comprobantes_delete_own" on storage.objects;

create policy "comprobantes_select_own" on storage.objects
  for select to authenticated
  using (bucket_id = 'comprobantes' and (select private.is_authorized_member()));

create policy "comprobantes_insert_own" on storage.objects
  for insert to authenticated
  with check (bucket_id = 'comprobantes' and (select private.is_authorized_member()));

create policy "comprobantes_update_own" on storage.objects
  for update to authenticated
  using (bucket_id = 'comprobantes' and (select private.is_authorized_member()))
  with check (bucket_id = 'comprobantes' and (select private.is_authorized_member()));

create policy "comprobantes_delete_own" on storage.objects
  for delete to authenticated
  using (bucket_id = 'comprobantes' and (select private.is_authorized_member()));

-- 7. Vista v_productos_por_cliente: agrupar por cliente y producto sin separar por user_id
create or replace view public.v_productos_por_cliente
with (security_invoker = true) as
select
  min(ti.user_id::text)::uuid as user_id,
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
group by ti.cliente_id, c.nombre, ti.producto_normalizado;

grant select on public.v_productos_por_cliente to authenticated;

-- 8. Asegurar REPLICA IDENTITY FULL para eventos UPDATE/DELETE limpios en Supabase Realtime
alter table public.clientes replica identity full;
alter table public.movimientos replica identity full;
alter table public.tique_items replica identity full;
alter table public.cheques replica identity full;
