create extension pgcrypto;
create schema app; create schema lost; create schema canc; create schema inj;
create type app.mood as enum ('sad','ok');
create table app.customer(id text primary key, name text, created timestamp(3), data bytea, score float8, status text);
insert into app.customer values
 ('k1','Ann','2026-01-01 10:00:00.123','\x0a0b',1.5,'new'),
 ('k2','Bob','2026-01-02 11:00:00','\xff00',-2.25,'vip'),
 ('k3','Cy','2026-01-03 12:00:00.5','\x',null,'new'),
 ('k4','Dee',null,'\xab',3.75,'new');
create table app.keyless(a int, b text);
insert into app.keyless values (1,'x'),(2,'y'),(2,'y'),(3,'z');
create table app.big(id int primary key, a text, b text, c text);
insert into app.big values (1, repeat('a',50000000), repeat('b',50000000), repeat('c',50000000)),
                           (2, repeat('a',50000000), repeat('b',50000000), repeat('c',50000000));
create table app.a(id int primary key);
create table app.b(id int primary key, a_id int references app.a(id));
insert into app.a values (1),(2); insert into app.b values (10,1),(20,2);
create table app.t1(id int primary key, qty int, constraint chk_positive check (qty > 0));
create table app.t2(id int primary key, qty int, constraint chk_positive check (qty > 0));
create view app.v1 as select id from app.customer;
create view app.v2 as select id, name from app.customer;
create table app.items(id serial primary key, label text);
create table app.moody(id int primary key, m app.mood);
create table lost.tbl(id int primary key);
create sequence app.cnt; select nextval('app.cnt');
create table canc.x(id int primary key); create table canc.y(id int primary key);
select format('create table inj.%I (id int primary key)', E'evil\nDROP TABLE victim; --') \gexec
create schema enm;
create type enm.mood as enum ('sad','ok');
create table enm.t(id int primary key, m enm.mood, n numeric(12,2), arr int[], j jsonb, ts timestamptz(3));
insert into enm.t values (1,'ok',12.50,'{1,2}','{"a":1}','2026-02-03 04:05:06.789+00');
alter table enm.t add column tz timetz, add column big numeric(38,18), add column ta text[];
update enm.t set tz = '10:11:12+02', big = 12345678901234567890.123456789012345678, ta = array['a,b','c"d','e f'];
create table enm.f(id float8 primary key, v text);
insert into enm.f values (1.5,'a'),(2.25,'b');
create schema uni; create table uni.t(id text primary key);
insert into uni.t values ('a'), (chr(65374)), (chr(128512));
create schema seq; create sequence seq."MySeq";
create table seq.t(id bigint primary key default nextval('seq."MySeq"'));
alter sequence seq."MySeq" owned by seq.t.id;
create table seq.e(id serial primary key);
create schema fk;
create table fk.parent2(id int, constraint zzz_pk primary key (id));
create table fk.child2(a_id int, constraint aaa_fk foreign key (a_id) references fk.parent2(id));
create schema idx;
create table idx.p(a int not null); create unique index p_a_uq on idx.p(a);
create table idx.c(a int references idx.p(a));
create schema vw; create table vw.t(id int primary key); create view vw.v as select * from vw.t;
revoke execute on function pg_control_system() from public;
select current_setting('server_version_num')::int >= 180000 as v18 \gset
\if :v18
create schema v18;
create table v18.t(id int primary key, a int, v int generated always as (a * 2) virtual);
insert into v18.t(id, a) values (1, 5);
create table v18.m(id int primary key, a int, v int generated always as (a * 2) virtual);
\endif
