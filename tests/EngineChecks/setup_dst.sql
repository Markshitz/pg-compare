create extension pgcrypto;
create schema app;
create table app.customer(id text primary key, name text, created timestamp(3), data bytea, score float8, status text);
insert into app.customer values
 ('k1','Ann','2026-01-01 10:00:00.123','\x0a0b',1.5,'new'),
 ('k2','Bob','2026-01-02 11:00:00','\xff00',-2.25,'old');
create table app.keyless(a int, b text); insert into app.keyless values (1,'x'),(2,'y'),(3,'z');
create table app.big(id int primary key, a text, b text, c text);
insert into app.big values (1, repeat('a',50000000), repeat('b',50000000), repeat('c',50000000)),
                           (2, repeat('a',50000000), repeat('b',50000000), repeat('c',49999999)||'d');
create table app.a(id int primary key);
create table app.b(id int primary key, a_id int references app.a(id));
create table app.t1(id int primary key, qty int);
create table app.t2(id int primary key, qty int);
create view app.v1 as select id from app.customer;
create sequence app.cnt;
create table public.victim(id int);
create schema enm;
create type enm.mood as enum ('sad','ok');
create table enm.t(id int primary key, m enm.mood, n numeric(12,2), arr int[], j jsonb, ts timestamptz(3));
alter table enm.t add column tz timetz, add column big numeric(38,18), add column ta text[];
create table enm.f(id float8 primary key, v text);
insert into enm.f values (1.5,'a');
create schema uni; create table uni.t(id text primary key);
insert into uni.t values ('a'), (chr(128512));
create schema seq; create sequence seq."MySeq";
create table seq.t(id bigint primary key default nextval('seq."MySeq"'));
alter sequence seq."MySeq" owned by seq.t.id;
insert into seq.t values (1),(2),(3),(4),(5);
create table seq.e(id serial primary key);
create schema fk; create table fk.parent2(id int); create table fk.child2(a_id int);
create schema idx; create table idx.p(a int not null); create table idx.c(a int);
create schema vw; create table vw.t(id int primary key); create view vw.v as select * from vw.t;
revoke execute on function pg_control_system() from public;
select current_setting('server_version_num')::int >= 180000 as v18 \gset
\if :v18
create schema v18;
create table v18.t(id int primary key, a int, v int generated always as (a * 2) virtual);
\endif
